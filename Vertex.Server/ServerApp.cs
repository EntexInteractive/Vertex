using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Grpc.AspNetCore.Web;
using Amazon.Runtime;
using Amazon.S3;
using EntexInteractive.Extensions.Diagnostics;
using EntexInteractive.Extensions.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;
using Microsoft.OpenApi;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;
using Vertex.Core.Net;
using Vertex.Server.Agents;
using Vertex.Server.Builds;
using Vertex.Server.Access;
using Vertex.Server.Auth;
using Vertex.Server.Branches;
using Vertex.Server.Database;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using Vertex.Server.Events;
using Vertex.Server.Telemetry;
using Vertex.Server.FileServices;
using Vertex.Server.History;
using Vertex.Server.Shelving;
using Vertex.Server.Groups;
using Vertex.Server.Grpc;
using Vertex.Server.Projects;
using Vertex.Server.Services;
using Vertex.Server.Storage;
using Vertex.Server.Users;

namespace Vertex.Server
{
    /// <summary>
    /// Provides the application entry point for the server host.
    /// </summary>
    public static class ServerApp
    {
        /// <summary>
        /// Room for gRPC's message framing (5 bytes per message) on top of the largest message, in a gRPC request body.
        /// </summary>
        private const int GrpcFramingAllowance = 64 * 1024;

        /// <summary>
        /// Configures and starts the server application, including hosting, middleware, API endpoints, gRPC services, static file handling, and runtime integrations.
        /// </summary>
        /// <param name="args">Command-line arguments provided to the application at startup.</param>
        /// <return>A task that represents the asynchronous operation of building and running the server application.</return>
        public static async Task Main(string[] args)
        {
            ServerSettings settings = ServerSettings.FromEnvironment();

            // 'VertexServer health' is the container's health check: it asks the running server and exits, without
            // building a host of its own.
            if (args is ["health"])
            {
                Environment.ExitCode = await HealthProbe.RunAsync(settings);
                return;
            }

            AssemblyName assembly = Assembly.GetExecutingAssembly().GetName();

            // Resolve appsettings.json and wwwroot next to the executable rather than the working directory, so a
            // standalone server logs and serves the UI correctly no matter where it's started from.
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory,
                WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
            });
            
            builder.Host.UseSerilog((context, services, configuration) => configuration.ReadFrom.Configuration(context.Configuration));
            Log.Information("{AssemblyName} [Version {AssemblyVersion}]", assembly.Name, assembly.Version);
            
            string region = settings.Storage.Region;
            string serviceUrl = settings.Storage.Endpoint;
            builder.Services.AddSingleton<IAmazonS3>(_ =>
            {
                // Bounded, so one stuck S3 call can't hold a transfer slot for minutes: a chunk is at most 4 MB, and a
                // failed call surfaces to the client as Unavailable (see ExceptionInterceptor).
                AmazonS3Config s3Config = new()
                {
                    Timeout = TimeSpan.FromSeconds(30),
                    MaxErrorRetry = 3,
                    ServiceURL = serviceUrl,
                    // Setting ServiceURL clears RegionEndpoint, and without a region the SDK searches app config, the
                    // environment and ~/.aws for one on every call (six caught exceptions per S3 request). Sign with
                    // the configured region instead.
                    AuthenticationRegion = region,
                    ForcePathStyle = true
                };

                AWSCredentials? credentials = settings.Storage.AccessKey is null ? null : new BasicAWSCredentials(settings.Storage.AccessKey, settings.Storage.SecretKey);
                return credentials is null ? new AmazonS3Client(s3Config) : new AmazonS3Client(credentials, s3Config);
            });

            builder.Services.AddSingleton(settings);
            builder.Services.AddSingleton<IContentStore, S3ContentStore>();
            builder.Services.AddSingleton<TransferBudget>();
            builder.Services.AddSingleton<FilesRepository>();
            builder.Services.AddHostedService<GarbageCollector>();
            builder.Services.AddSingleton<ContentVerifier>();

            // Loaded up front so a bad certificate or key stops the server with a clear message, not at the first handshake.
            TlsCertificateSelector? certificates = settings.UseTls ? TlsCertificateSelector.Load(settings.TlsCertificates) : null;
            if (certificates is not null)
            {
                foreach ((X509Certificate2 certificate, IReadOnlyList<string> names) in certificates.Certificates)
                    Log.Information("TLS certificate {Subject} for {Names}, valid until {Expires:yyyy-MM-dd}", certificate.Subject, string.Join(", ", names), certificate.NotAfter);
            }

            builder.WebHost.ConfigureKestrel(options =>
            {
                // Prometheus scrapes plain HTTP/1.1 on its own port, which isn't put behind the public proxy.
                if (settings.MetricsPort is int metricsPort) options.ListenAnyIP(metricsPort, listenOptions => listenOptions.Protocols = HttpProtocols.Http1);

                // Larger HTTP/2 flow-control windows let a single upload stream fill high-latency links;
                // per-stream throughput is bounded by window size / round-trip time.
                options.Limits.Http2.InitialStreamWindowSize = FileTransferLimits.StreamWindowSize;
                options.Limits.Http2.InitialConnectionWindowSize = FileTransferLimits.ConnectionWindowSize;
                options.Limits.Http2.MaxStreamsPerConnection = 1000;
                options.ListenAnyIP(settings.HttpPort, listenOptions =>
                {
                    if (certificates is not null)
                    {
                        // With TLS, ALPN picks HTTP/1.1 or HTTP/2 per connection, so proxies that reach the origin
                        // over HTTP/1.1 (Cloudflare's default) work alongside gRPC over HTTP/2. Each connection gets
                        // the certificate for the name it asked for, e.g. the Cloudflare Origin certificate for the
                        // tunnel and a private-CA one for clients on the LAN that connect by IP address.
                        listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
                        listenOptions.UseHttps(https => https.ServerCertificateSelector = (_, hostName) => certificates.Select(hostName));
                    }
                    else
                    {
                        // Without TLS there is no way to negotiate, and Kestrel answers HTTP/2 requests with
                        // HTTP_1_1_REQUIRED if HTTP/1.1 is also enabled. gRPC needs HTTP/2, so serve only that.
                        listenOptions.Protocols = HttpProtocols.Http2;
                    }
                });
            });

            // Database services
            Dapper.DefaultTypeMap.MatchNamesWithUnderscores = true;
            builder.Services.AddSingleton<DatabaseMigrator>();
            builder.Services.AddSingleton<PostgresDatabase>();
            builder.Services.AddSingleton<DapperContext>();

            builder.Services.AddScoped<BranchesRepository>();
            builder.Services.AddScoped<ProjectsRepository>();
            builder.Services.AddScoped<UsersRepository>();
            builder.Services.AddScoped<UserAccounts>();
            builder.Services.AddScoped<GroupsRepository>();
            builder.Services.AddScoped<GroupAdmin>();
            builder.Services.AddScoped<ServiceAccounts>();
            builder.Services.AddScoped<BranchCreation>();
            builder.Services.AddScoped<ManualMerges>();
            builder.Services.AddScoped<TokensRepository>();
            builder.Services.AddScoped<AccessService>();
            builder.Services.AddScoped<RevisionsRepository>();
            builder.Services.AddScoped<MergesRepository>();
            builder.Services.AddScoped<AutoMerger>();
            builder.Services.AddScoped<UpstreamsRepository>();
            builder.Services.AddScoped<BranchGraphRepository>();
            builder.Services.AddScoped<UpstreamLinks>();
            builder.Services.AddScoped<LocksRepository>();
            builder.Services.AddScoped<ShelvesRepository>();
            builder.Services.AddSingleton<ProjectWriteQueue>();

            // Project events: the journal, pub/sub across instances, server-side handlers and pruning.
            builder.Services.AddSingleton<EventStore>();
            builder.Services.AddSingleton<NotificationService>();
            builder.Services.AddSingleton<INotificationService>(services => services.GetRequiredService<NotificationService>());
            builder.Services.AddHostedService(services => services.GetRequiredService<NotificationService>());
            builder.Services.AddSingleton<ServerEvents>();
            builder.Services.AddHostedService(services => services.GetRequiredService<ServerEvents>());
            builder.Services.AddHostedService<EventDispatcher>();
            builder.Services.AddHostedService<EventPruner>();
            if (builder.Environment.IsDevelopment()) builder.Services.AddSingleton<IEventHandler, LoggingEventHandler>();
            builder.Services.AddSingleton<IEventHandler, MergeChainRetryHandler>();

            // Build agents: their logins, the job queue, and the dispatcher handing jobs to the agents connected here.
            builder.Services.AddSingleton<AgentsRepository>();
            builder.Services.AddSingleton<JobsRepository>();
            builder.Services.AddSingleton<JobDispatcher>();
            builder.Services.AddHostedService(services => services.GetRequiredService<JobDispatcher>());
            builder.Services.AddScoped<AgentAdmin>();

            // Builds: definitions in .vertex/builds/, the builds started from them (by hand or by a revision) and their jobs.
            builder.Services.AddSingleton<BuildDefinitions>();
            builder.Services.AddSingleton<BuildsRepository>();
            builder.Services.AddScoped<BuildService>();
            builder.Services.AddSingleton<JobLogs>();
            builder.Services.AddSingleton<JobLogReader>();
            builder.Services.AddSingleton<JobLogSignals>();
            builder.Services.AddHostedService(services => services.GetRequiredService<JobLogSignals>());
            builder.Services.AddHostedService<JobLogMaintenance>();
            builder.Services.AddSingleton<IEventHandler, BuildTriggerHandler>();

            // Authentication: opaque bearer tokens from 'vx login'. Every endpoint requires a logged-in user unless it
            // opts out with [AllowAnonymous] (server info, login), which covers REST and gRPC alike.
            builder.Services.AddSingleton<LoginThrottle>();
            builder.Services.AddScoped<LoginService>();

            // Take the client's address from X-Forwarded-For, but only when it was set by a trusted proxy (loopback
            // or VX_TRUSTED_PROXIES); anyone else could fake it. Login limits are per client address.
            builder.Services.Configure<ForwardedHeadersOptions>(options =>
            {
                foreach (System.Net.IPNetwork network in settings.TrustedProxies) options.KnownIPNetworks.Add(network);
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
                options.ForwardLimit = null;
            });
            builder.Services.AddHostedService<AdminBootstrapper>();
            // Build agents log in with their own tokens under their own scheme, which only the agent hub asks for; the fallback
            // policy names the user scheme, so an agent's token is refused everywhere else.
            builder.Services.AddAuthentication(VertexClaims.Scheme)
                .AddScheme<AuthenticationSchemeOptions, TokenAuthenticationHandler>(VertexClaims.Scheme, null)
                .AddScheme<AuthenticationSchemeOptions, AgentAuthenticationHandler>(AgentTokens.Scheme, null);
            builder.Services.AddAuthorization(options =>
            {
                options.FallbackPolicy = new AuthorizationPolicyBuilder(VertexClaims.Scheme).RequireAuthenticatedUser().Build();
            });
            
            // Caching services
            builder.Services.AddSingleton<CacheContext>();
            builder.Services.AddHostedService<RedisSubscriber>();
            builder.Services.AddStackExchangeRedisCache(options =>
            {
                options.Configuration = settings.RedisConnectionString;
            });

            builder.Services.AddMemoryCache();
            builder.Services.AddHybridCache(options =>
            {
                // Cached values are small rows and lists; nothing large may reach Redis, which runs one command at a
                // time. Larger values are logged and not cached.
                options.MaximumPayloadBytes = 256 * 1024;
                options.DefaultEntryOptions = new HybridCacheEntryOptions
                {
                    LocalCacheExpiration = TimeSpan.FromMinutes(5),
                    Expiration = TimeSpan.FromMinutes(15)
                };
            }).AddSerializerFactory(new NewtonsoftCacheSerializerFactory());

            // Metrics for Prometheus/Grafana: request durations and Kestrel connections (ASP.NET Core's built-in meters,
            // which include gRPC calls by route), the .NET runtime, Npgsql, and Vertex's own (VertexMetrics).
            if (settings.MetricsPort is not null)
            {
                builder.Services.AddOpenTelemetry()
                    .ConfigureResource(resource => resource.AddService("vertex-server", serviceVersion: typeof(ServerApp).Assembly.GetName().Version?.ToString()))
                    .WithMetrics(metrics => metrics
                        .AddMeter("Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Server.Kestrel", "System.Runtime", "Npgsql", VertexMetrics.MeterName)
                        .AddPrometheusExporter());
            }

            // Health for container orchestrators and load balancers (see HealthProbe). Postgres down is Unhealthy;
            // Redis down is only Degraded, since the server keeps working without its cache. S3 isn't asked, so a probe
            // every few seconds costs one 'SELECT 1' and one Redis PING. The timeouts keep the answer inside the probe's 4 s.
            builder.Services.AddHealthChecks()
                .AddCheck<PostgresDatabase>("postgres", HealthStatus.Unhealthy, timeout: TimeSpan.FromSeconds(3))
                .AddCheck<CacheContext>("redis", HealthStatus.Degraded, timeout: TimeSpan.FromSeconds(2));

            // Background Services
            builder.Services.AddSingleton<ProcessMonitor>();

            // Add services to the container.
            builder.Services.AddGrpc(options =>
            {
                // Exceptions become a status the client can act on (Unavailable, Cancelled, Internal), not Unknown.
                options.Interceptors.Add<ExceptionInterceptor>();

                // Transfers are streamed in bounded messages; file size is not tied to a gRPC message limit.
                options.MaxReceiveMessageSize = FileTransferLimits.MaximumMessageSize;
                options.MaxSendMessageSize = FileTransferLimits.MaximumMessageSize;
            }).AddServiceOptions<RevisionService>(options =>
            {
                // A submit lists every changed file in one request.
                options.MaxReceiveMessageSize = FileTransferLimits.MaximumSubmitMessageSize;
            });
            
            builder.Services.AddGrpcReflection();
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddControllers().AddNewtonsoftJson(options =>
            {
                options.SerializerSettings.Converters.Add(new StringEnumConverter { NamingStrategy = new CamelCaseNamingStrategy() });
            });
            
            builder.Services.AddOpenApi();
            builder.Services.AddSwaggerGen(gen =>
            {
                gen.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
                {
                    Name = "Authorization",
                    Description = "For api bearer access.",
                    In = ParameterLocation.Header,
                    Type = SecuritySchemeType.Http,
                    BearerFormat = "vxp_ token from vx login",
                    Scheme = "Bearer"
                });

                gen.AddSecurityRequirement(document => new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference("Bearer", document)] = new List<string>()
                });
            });

            WebApplication app = builder.Build();

            // Bring the database schema up to date before any hosted service runs or any request is accepted. On
            // failure, exit non-zero so a container restart policy retries once the cause is fixed.
            try
            {
                await app.Services.GetRequiredService<DatabaseMigrator>().MigrateAsync();
            }
            catch (InvalidOperationException ex)
            {
                Log.Fatal(ex, "{Message}", ex.Message);
                await Log.CloseAndFlushAsync();
                Environment.ExitCode = 1;
                return;
            }

            // 'VertexServer migrate' only brings the schema up to date, for upgrading ahead of a rollout and for the
            // migration check in CI.
            if (args is ["migrate"])
            {
                Log.Information("Database schema is up to date");
                await Log.CloseAndFlushAsync();
                return;
            }

            // 'VertexServer verify [--deep] [--repair]' checks that every file a revision refers to is stored (see
            // ContentVerifier), alongside a running server, and exits.
            if (args is ["verify", ..])
            {
                string[] unknown = args[1..].Where(a => a is not ("--deep" or "--repair")).ToArray();
                if (unknown.Length > 0)
                {
                    Log.Error("Unknown option {Option}. Usage: VertexServer verify [--deep] [--repair]", unknown[0]);
                    Environment.ExitCode = 2;
                }
                else
                {
                    Environment.ExitCode = await app.Services.GetRequiredService<ContentVerifier>().RunAsync(args.Contains("--deep"), args.Contains("--repair"), CancellationToken.None);
                }

                await Log.CloseAndFlushAsync();
                return;
            }

            // Configure the HTTP request pipeline.
            if (app.Environment.IsDevelopment())
            {
                app.MapOpenApi().AllowAnonymous();
                app.MapGrpcReflectionService().AllowAnonymous();
                //app.UseDeveloperExceptionPage();
                app.UseSwagger();
                app.UseSwaggerUI();
            }

            // Middleware
            app.UseForwardedHeaders();

            // Kestrel refuses request bodies over 30 MB, and the gRPC-Web path doesn't lift that, so a submit of more
            // than ~120,000 files (one message listing every file) failed with "Unknown: Exception was thrown by handler"
            // before the service ran. gRPC already limits each message (MaximumSubmitMessageSize for Submit,
            // MaximumMessageSize for the rest), so let gRPC calls through up to the largest of those; REST keeps the
            // default.
            app.Use((context, next) =>
            {
                if (context.Request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true &&
                    context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
                {
                    bodySize.MaxRequestBodySize = FileTransferLimits.MaximumSubmitMessageSize + GrpcFramingAllowance;
                }

                return next(context);
            });

            // Serve only the generated React files, even when development static assets are registered. Without them
            // every page falls through to the login requirement and answers 401, so say why.
            Directory.CreateDirectory(app.Environment.WebRootPath);
            if (!File.Exists(Path.Combine(app.Environment.WebRootPath, "index.html")))
            {
                Log.Warning("The web UI is missing from {WebRoot}: build Vertex.Web (npm run build) and copy its dist folder there, or use the server image", app.Environment.WebRootPath);
            }

            using PhysicalFileProvider reactFiles = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(app.Environment.WebRootPath);
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = reactFiles });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = reactFiles });

            app.UseAuthentication();
            app.UseAuthorization();
            
            // Accept gRPC-Web as well as native gRPC. gRPC-Web carries the call status in the response body instead of HTTP/2 trailers, which some proxies (Cloudflare Tunnel) drop.
            app.UseGrpcWeb(new GrpcWebOptions { DefaultEnabled = true });
            app.MapGrpcService<GreeterService>();
            app.MapGrpcService<FileTransferService>();
            app.MapGrpcService<RevisionService>();
            app.MapGrpcService<LockService>();
            app.MapGrpcService<ShelfService>();
            app.MapGrpcService<EventFeedService>();
            app.MapGrpcService<AgentHubService>();
            app.MapGrpcService<BuildLogsService>();
            
            // The metrics port is plain HTTP on purpose (Prometheus scrapes it inside the network), so it must not be redirected to the TLS port.
            if (settings.MetricsPort is int scrapePort)
            {
                app.UseWhen(context => context.Connection.LocalPort != scrapePort, branch => branch.UseHttpsRedirection());
                app.MapPrometheusScrapingEndpoint().RequireHost($"*:{scrapePort}").AllowAnonymous();
            }
            else
            {
                app.UseHttpsRedirection();
            }
                
            app.MapControllers();
            app.MapHealthChecks(HealthProbe.Path).AllowAnonymous();
            await app.RunAsync();
        }
    }
}
