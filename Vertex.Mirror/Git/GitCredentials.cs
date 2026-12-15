// Copyright 2026 Entex Interactive

using System.Text;

namespace Vertex.Mirror.Git
{
    /// <summary>
    /// How git logs in to the repository. SSH keys and credential helpers need nothing here; HTTPS tokens are handed to
    /// git through environment variables (<c>GIT_CONFIG_*</c>), so they never show up in a process list.
    /// </summary>
    public interface IGitCredentials
    {
        /// <summary>
        /// Environment variables for one git command, e.g. the current token as an <c>Authorization</c> header.
        /// </summary>
        Task<IReadOnlyDictionary<string, string>> GetEnvironmentAsync(CancellationToken ct);

        /// <summary>
        /// Who commits mirrored revisions when the configuration doesn't say: the GitHub App's bot, or null.
        /// </summary>
        Task<(string Name, string Email)?> GetIdentityAsync(CancellationToken ct);
    }

    /// <summary>
    /// A fixed HTTPS token (a deploy token, a personal access token of a dedicated account, a GitLab project token).
    /// </summary>
    public sealed class TokenCredentials(string username, string token) : IGitCredentials
    {
        private readonly IReadOnlyDictionary<string, string> _environment = HeaderEnvironment(username, token);

        public Task<IReadOnlyDictionary<string, string>> GetEnvironmentAsync(CancellationToken ct)
        {
            return Task.FromResult(_environment);
        }

        public Task<(string Name, string Email)?> GetIdentityAsync(CancellationToken ct)
        {
            return Task.FromResult<(string Name, string Email)?>(null);
        }

        /// <summary>
        /// Basic authentication for every HTTPS request git makes, and no credential helper, so a helper's stored
        /// login can't be used instead.
        /// </summary>
        public static IReadOnlyDictionary<string, string> HeaderEnvironment(string username, string token)
        {
            string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{token}"));
            return new Dictionary<string, string>
            {
                ["GIT_CONFIG_COUNT"] = "2",
                ["GIT_CONFIG_KEY_0"] = "http.extraHeader",
                ["GIT_CONFIG_VALUE_0"] = $"Authorization: Basic {basic}",
                ["GIT_CONFIG_KEY_1"] = "credential.helper",
                ["GIT_CONFIG_VALUE_1"] = string.Empty
            };
        }
    }
}
