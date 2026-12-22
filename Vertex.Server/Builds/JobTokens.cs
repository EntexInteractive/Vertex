// Copyright 2026 Entex Interactive

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace Vertex.Server.Builds
{
    /// <summary>
    /// Job tokens: <c>vxj_</c> followed by 32 random bytes in base64url, made when an agent is given a job and sent with
    /// it. Only their SHA-256 is kept (<c>agents.jobs.token_hash</c>), and only while the agent has the job.
    /// </summary>
    /// <remarks>
    /// A job token logs in as the user who asked for the job (so their access still applies) but can do much less: read
    /// the job's project, through the calls a sync makes (<see cref="AllowedPaths"/>), and nothing else. Locks are left
    /// out on purpose, so build machines never mirror people's locks as read-only files. The agent keeps the token to
    /// itself; build steps never see it.
    /// </remarks>
    public static class JobTokens
    {
        public const string Prefix = "vxj_";

        /// <summary>The claim holding the only project a job token can read.</summary>
        public const string ProjectClaim = "vx:job-project";

        /// <summary>The claim holding the job's id.</summary>
        public const string JobClaim = "vx:job";

        /// <summary>The gRPC calls a job token may make: what syncing a workspace needs.</summary>
        public static readonly string[] AllowedPaths =
        [
            "/files.Revisions/GetHeadChanges",
            "/files.Files/GetManifest",
            "/files.Files/DownloadChunks"
        ];

        public static string Create()
        {
            return Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public static byte[] Hash(string token)
        {
            return SHA256.HashData(Encoding.UTF8.GetBytes(token));
        }

        /// <summary>
        /// The project a job token is limited to, or null for a user's own login.
        /// </summary>
        public static Guid? GetJobProject(this ClaimsPrincipal user)
        {
            return Guid.TryParse(user.FindFirstValue(ProjectClaim), out Guid project) ? project : null;
        }
    }
}
