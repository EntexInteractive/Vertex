// Copyright 2026 Entex Interactive

using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Encodings.Web;
using EntexInteractive.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Vertex.Server.Auth
{
    /// <summary>
    /// Authenticates <c>Authorization: Bearer vxp_...</c> on REST and gRPC calls alike, and the browser's login cookie
    /// (<see cref="WebSession"/>) on calls that also carry <see cref="WebSession.ClientHeader"/>.
    /// </summary>
    /// <remarks>
    /// The session comes from the cache, so an authenticated call normally costs no database round trip. Token use is
    /// recorded at most once a minute per token per server instance, so the hot path does no writes either.
    /// </remarks>
    public sealed class TokenAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        private static readonly ConcurrentDictionary<Guid, long> LastTouched = new();
        private static readonly long TouchIntervalMs = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;

        private readonly TokensRepository _tokens;
        private readonly Agents.JobsRepository _jobs;

        public TokenAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, TokensRepository tokens,
            Agents.JobsRepository jobs)
            : base(options, logger, encoder)
        {
            _tokens = tokens;
            _jobs = jobs;
        }

        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string? token = ReadToken();
            if (token is null) return AuthenticateResult.NoResult();

            // Build agents' tokens log in under their own scheme, which only the agent hub accepts.
            if (token.StartsWith(Agents.AgentTokens.Prefix, StringComparison.Ordinal)) return AuthenticateResult.NoResult();
            if (token.StartsWith(Builds.JobTokens.Prefix, StringComparison.Ordinal)) return await AuthenticateJobAsync(token);

            if (!token.StartsWith(AccessTokens.Prefix, StringComparison.Ordinal)) return AuthenticateResult.Fail("Unrecognized token.");

            TokenSession? session = await _tokens.FindSessionAsync(AccessTokens.Hash(token));
            long now = (long)UnixTime.Now.TotalMilliseconds;
            if (session is null || session.ExpiresAt <= now) return AuthenticateResult.Fail("The token is invalid or expired.");

            long last = LastTouched.GetValueOrDefault(session.TokenId);
            if (now - last >= TouchIntervalMs)
            {
                LastTouched[session.TokenId] = now;
                await _tokens.TouchAsync(session.TokenId, Context.RequestAborted);
            }

            List<Claim> claims =
            [
                new(ClaimTypes.NameIdentifier, session.UserId.ToString()),
                new(ClaimTypes.Name, session.Username),
                new(VertexClaims.TokenId, session.TokenId.ToString())
            ];

            if (session.IsAdmin) claims.Add(new Claim(VertexClaims.Admin, "true"));

            ClaimsPrincipal principal = new(new ClaimsIdentity(claims, VertexClaims.Scheme));
            return AuthenticateResult.Success(new AuthenticationTicket(principal, VertexClaims.Scheme));
        }

        /// <summary>
        /// A build job's token: the user who asked for the job, limited to reading the job's project through the calls a
        /// sync makes, and only while an agent has the job.
        /// </summary>
        private async Task<AuthenticateResult> AuthenticateJobAsync(string token)
        {
            if (!Builds.JobTokens.AllowedPaths.Contains(Request.Path.Value, StringComparer.Ordinal))
                return AuthenticateResult.Fail("A build job's token can only sync its project.");

            Agents.JobTokenSession? session = await _jobs.FindTokenAsync(Builds.JobTokens.Hash(token), Context.RequestAborted);
            if (session is null) return AuthenticateResult.Fail("The job's token expired: the job finished, or went to another agent.");

            List<Claim> claims =
            [
                new(ClaimTypes.NameIdentifier, session.UserId.ToString()),
                new(ClaimTypes.Name, session.Username),
                new(Builds.JobTokens.ProjectClaim, session.ProjectId.ToString()),
                new(Builds.JobTokens.JobClaim, session.JobId.ToString())
            ];

            ClaimsPrincipal principal = new(new ClaimsIdentity(claims, VertexClaims.Scheme));
            return AuthenticateResult.Success(new AuthenticationTicket(principal, VertexClaims.Scheme));
        }

        /// <summary>
        /// The bearer token, else the login cookie when the call says it comes from the web UI. Requiring the header
        /// for the cookie means another site can't make the browser send it: a page can't set a custom header on a
        /// cross-site request without a CORS preflight, which this server never allows.
        /// </summary>
        private string? ReadToken()
        {
            string? header = Request.Headers.Authorization;
            if (!string.IsNullOrEmpty(header))
                return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;

            if (!Request.Headers.ContainsKey(WebSession.ClientHeader)) return null;
            return Request.Cookies.TryGetValue(WebSession.CookieName, out string? cookie) && cookie.Length > 0 ? cookie : null;
        }
    }
}
