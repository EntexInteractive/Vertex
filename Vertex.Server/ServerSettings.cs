// Copyright 2026 Entex Interactive

using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Vertex.Server
{
    /// <summary>
    /// Server configuration, read from environment variables at startup. Every setting the server needs is
    /// listed here, so this class is the single reference for deployment configuration.
    /// </summary>
    /// <remarks>
    /// When <see cref="StorageSettings.AccessKey"/> and <see cref="StorageSettings.SecretKey"/> are unset, the AWS SDK
    /// falls back to its default credential chain (AWS_ACCESS_KEY_ID / AWS_SECRET_ACCESS_KEY, web identity such as
    /// EKS IRSA or pod identity, instance profile).
    /// </remarks>
    public sealed class ServerSettings
    {
        public const string HttpPortVariable = "VX_HTTP_PORT";
        public const string PostgresVariable = "VX_POSTGRES_CONNECTION";
        public const string RedisVariable = "VX_REDIS_CONNECTION";
        public const string S3EndpointVariable = "VX_S3_ENDPOINT";
        public const string S3RegionVariable = "VX_S3_REGION";
        public const string S3BucketVariable = "VX_S3_BUCKET";
        public const string S3AccessKeyVariable = "VX_S3_ACCESS_KEY";
        public const string S3SecretKeyVariable = "VX_S3_SECRET_KEY";
        public const string TlsCertificateVariable = "VX_TLS_CERT";
        public const string TlsKeyVariable = "VX_TLS_KEY";
        public const string AdminPasswordVariable = "VX_ADMIN_PASSWORD";
        public const string TrustedProxiesVariable = "VX_TRUSTED_PROXIES";
        public const string MetricsPortVariable = "VX_METRICS_PORT";
        public const string GcIntervalVariable = "VX_GC_INTERVAL_DAYS";
        public const string GcGraceVariable = "VX_GC_GRACE_DAYS";
        public const string BuildLogDaysVariable = "VX_BUILD_LOG_DAYS";

        /// <summary>Port Kestrel listens on. Default 5000.</summary>
        public required int HttpPort { get; init; }

        /// <summary>
        /// PEM certificate and private key files, one pair per certificate. When set, the port uses TLS and serves
        /// both HTTP/1.1 and HTTP/2 (negotiated with ALPN), which proxies such as Cloudflare need. When unset, the port
        /// serves clear-text HTTP/2 only, for local development and traffic inside a cluster.
        /// </summary>
        /// <remarks>
        /// <c>VX_TLS_CERT</c> and <c>VX_TLS_KEY</c> take several paths separated by <c>;</c>, paired in order, so one
        /// port can answer under several names with different certificates: for example a Cloudflare Origin
        /// certificate for the tunnel and a private-CA certificate for the server's LAN address. Each connection gets
        /// the certificate for the name it asked for (see <see cref="TlsCertificateSelector"/>).
        /// </remarks>
        public IReadOnlyList<TlsCertificateFiles> TlsCertificates { get; init; } = [];

        public bool UseTls => TlsCertificates.Count > 0;

        /// <summary>Npgsql connection string. Required.</summary>
        public required string PostgresConnectionString { get; init; }

        /// <summary>StackExchange.Redis configuration string. Default <c>redis:6379</c>.</summary>
        public required string RedisConnectionString { get; init; }

        public required StorageSettings Storage { get; init; }

        /// <summary>
        /// Password for the <c>admin</c> account the server creates on first start, while no users exist. Ignored
        /// once any user exists, so it can stay set or be removed after the first start.
        /// </summary>
        public string? AdminPassword { get; init; }

        /// <summary>
        /// Proxies whose <c>X-Forwarded-For</c> header is trusted for the client's address, as addresses or CIDR
        /// ranges. Loopback is always trusted. Set it when the server sits behind a proxy or tunnel (for example
        /// Cloudflare Tunnel in another container); otherwise every client appears to come from the proxy, and they
        /// share one login limit.
        /// </summary>
        public IReadOnlyList<IPNetwork> TrustedProxies { get; init; } = [];

        /// <summary>
        /// Port serving Prometheus metrics on <c>/metrics</c> (plain HTTP), or null to turn metrics off. Separate from
        /// <see cref="HttpPort"/> so a public proxy in front of the server never exposes them.
        /// </summary>
        public int? MetricsPort { get; init; }

        /// <summary>
        /// How often garbage collection runs (<see cref="FileServices.GarbageCollector"/>), or null when it's off
        /// (<c>VX_GC_INTERVAL_DAYS=0</c>). Default 7 days.
        /// </summary>
        public TimeSpan? GcInterval { get; init; } = TimeSpan.FromDays(7);

        /// <summary>
        /// How long content must stay unreferenced, and condemned, before garbage collection deletes it. Default 7 days;
        /// at least 15 minutes, longer than <see cref="FileServices.FilesRepository.CacheLifetime"/>.
        /// </summary>
        public TimeSpan GcGrace { get; init; } = TimeSpan.FromDays(7);

        /// <summary>
        /// How long the logs of build jobs are kept after the job finished, or null to keep them forever
        /// (<c>VX_BUILD_LOG_DAYS=0</c>). Default 30 days.
        /// </summary>
        public TimeSpan? BuildLogRetention { get; init; } = TimeSpan.FromDays(30);

        /// <summary>
        /// Reads and validates all settings from the environment.
        /// </summary>
        /// <exception cref="InvalidOperationException">One or more settings are missing or invalid; the message lists all of them.</exception>
        public static ServerSettings FromEnvironment()
        {
            List<string> errors = new();

            string portText = Read(HttpPortVariable) ?? "5000";
            if (!int.TryParse(portText, out int port) || port is < 1 or > 65535)
                errors.Add($"{HttpPortVariable} must be a port number between 1 and 65535 (got '{portText}').");

            string? postgres = Read(PostgresVariable);
            if (postgres is null)
                errors.Add($"{PostgresVariable} is required, e.g. 'Host=postgres;Port=5432;Database=vertex;Username=...;Password=...'.");

            string endpoint = Read(S3EndpointVariable) ?? "https://s3.amazonaws.com";
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out _))
                errors.Add($"{S3EndpointVariable} must be an absolute URL (got '{endpoint}').");

            string? accessKey = Read(S3AccessKeyVariable);
            string? secretKey = Read(S3SecretKeyVariable);
            if (accessKey is null != secretKey is null)
                errors.Add($"{S3AccessKeyVariable} and {S3SecretKeyVariable} must either both be set or both be unset.");

            string[] tlsCertificates = SplitPaths(Read(TlsCertificateVariable));
            string[] tlsKeys = SplitPaths(Read(TlsKeyVariable));
            List<TlsCertificateFiles> tls = new();
            if (tlsCertificates.Length != tlsKeys.Length)
            {
                errors.Add(tlsCertificates.Length == 0 || tlsKeys.Length == 0
                    ? $"{TlsCertificateVariable} and {TlsKeyVariable} must either both be set or both be unset."
                    : $"{TlsCertificateVariable} lists {tlsCertificates.Length} certificate(s) but {TlsKeyVariable} lists {tlsKeys.Length} key(s). " +
                      "Give one key per certificate, in the same order, separated by ';'.");
            }

            foreach (string path in tlsCertificates.Where(p => !File.Exists(p)))
                errors.Add($"{TlsCertificateVariable} points to '{path}', which does not exist.");

            foreach (string path in tlsKeys.Where(p => !File.Exists(p)))
                errors.Add($"{TlsKeyVariable} points to '{path}', which does not exist.");

            if (tlsCertificates.Length == tlsKeys.Length)
                tls.AddRange(tlsCertificates.Zip(tlsKeys, (certificate, key) => new TlsCertificateFiles(certificate, key)));

            string? adminPassword = Environment.GetEnvironmentVariable(AdminPasswordVariable);
            if (string.IsNullOrEmpty(adminPassword)) adminPassword = null;
            if (adminPassword is not null && adminPassword.Length < Auth.PasswordHasher.MinimumLength)
                errors.Add($"{AdminPasswordVariable} must be at least {Auth.PasswordHasher.MinimumLength} characters.");

            List<IPNetwork> trustedProxies = new();
            foreach (string entry in (Read(TrustedProxiesVariable) ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
            {
                if (TryParseNetwork(entry, out IPNetwork network)) trustedProxies.Add(network);
                else errors.Add($"{TrustedProxiesVariable} has '{entry}', which isn't an IP address or CIDR range such as '172.18.0.0/16'.");
            }

            int? metricsPort = null;
            if (Read(MetricsPortVariable) is string metricsText)
            {
                if (!int.TryParse(metricsText, out int parsed) || parsed is < 1 or > 65535)
                    errors.Add($"{MetricsPortVariable} must be a port number between 1 and 65535 (got '{metricsText}').");
                else if (parsed == port)
                    errors.Add($"{MetricsPortVariable} must differ from {HttpPortVariable} ({port}), so metrics stay off the public port.");
                else
                    metricsPort = parsed;
            }

            TimeSpan? gcInterval = TimeSpan.FromDays(7);
            if (Read(GcIntervalVariable) is string intervalText)
            {
                if (!TryParseDays(intervalText, out TimeSpan interval) || interval < TimeSpan.Zero)
                    errors.Add($"{GcIntervalVariable} must be a number of days, e.g. 7, or 0 to turn garbage collection off (got '{intervalText}').");
                else
                    gcInterval = interval == TimeSpan.Zero ? null : interval;
            }

            TimeSpan gcGrace = TimeSpan.FromDays(7);
            if (Read(GcGraceVariable) is string graceText)
            {
                if (!TryParseDays(graceText, out gcGrace) || gcGrace < MinimumGcGrace)
                    errors.Add($"{GcGraceVariable} must be a number of days of at least {MinimumGcGrace.TotalDays:0.##} ({MinimumGcGrace.TotalMinutes:0} minutes), e.g. 7 (got '{graceText}').");
            }

            TimeSpan? buildLogRetention = TimeSpan.FromDays(30);
            if (Read(BuildLogDaysVariable) is string logDaysText)
            {
                if (!TryParseDays(logDaysText, out TimeSpan retention) || retention < TimeSpan.Zero)
                    errors.Add($"{BuildLogDaysVariable} must be a number of days, e.g. 30, or 0 to keep build logs forever (got '{logDaysText}').");
                else
                    buildLogRetention = retention == TimeSpan.Zero ? null : retention;
            }

            if (errors.Count > 0)
                throw new InvalidOperationException("Invalid server configuration:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(e => "  - " + e)));

            return new ServerSettings
            {
                HttpPort = port,
                TlsCertificates = tls,
                PostgresConnectionString = postgres!,
                RedisConnectionString = Read(RedisVariable) ?? "redis:6379",
                AdminPassword = adminPassword,
                TrustedProxies = trustedProxies,
                MetricsPort = metricsPort,
                GcInterval = gcInterval,
                GcGrace = gcGrace,
                BuildLogRetention = buildLogRetention,
                Storage = new StorageSettings
                {
                    Endpoint = endpoint,
                    Region = Read(S3RegionVariable) ?? "us-east-1",
                    Bucket = Read(S3BucketVariable) ?? "vertex-storage",
                    AccessKey = accessKey,
                    SecretKey = secretKey
                }
            };
        }

        /// <summary>The shortest grace period: longer than an instance caches "already stored" answers.</summary>
        private static readonly TimeSpan MinimumGcGrace = TimeSpan.FromMinutes(15);

        /// <summary>
        /// Parses a number of days, decimals allowed (e.g. <c>0.5</c>).
        /// </summary>
        private static bool TryParseDays(string text, out TimeSpan value)
        {
            value = TimeSpan.Zero;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double days) || double.IsNaN(days) || days > 3650) return false;
            value = TimeSpan.FromDays(days);
            return true;
        }

        /// <summary>
        /// Parses a CIDR range, or a single address as a range holding just that address.
        /// </summary>
        private static bool TryParseNetwork(string text, out IPNetwork network)
        {
            if (text.Contains('/')) return IPNetwork.TryParse(text, out network);
            if (IPAddress.TryParse(text, out IPAddress? address))
            {
                network = new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
                return true;
            }

            network = default;
            return false;
        }

        /// <summary>
        /// A ';'-separated list of file paths (a path may contain spaces, so they don't separate).
        /// </summary>
        private static string[] SplitPaths(string? value)
        {
            return value is null ? [] : value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        /// <summary>
        /// Returns the variable's value, treating unset and blank the same.
        /// </summary>
        private static string? Read(string name)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
    }

    /// <summary>
    /// One TLS certificate: its PEM certificate file (the chain may follow it) and its PEM private key file.
    /// </summary>
    public sealed record TlsCertificateFiles(string CertificatePath, string KeyPath);

    public sealed class StorageSettings
    {
        /// <summary>S3-compatible endpoint URL. Default <c>https://s3.amazonaws.com</c>.</summary>
        public required string Endpoint { get; init; }

        /// <summary>Default <c>us-east-1</c>.</summary>
        public required string Region { get; init; }

        /// <summary>Default <c>vertex-storage</c>.</summary>
        public required string Bucket { get; init; }

        /// <summary>Optional; unset uses the AWS default credential chain.</summary>
        public string? AccessKey { get; init; }

        public string? SecretKey { get; init; }
    }
}
