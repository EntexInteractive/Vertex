// Copyright 2026 Entex Interactive

using Vertex.Core.Security;

namespace Vertex.Core.Data
{
    /// <summary>
    /// One user's or group's access level in a project. The details after <see cref="Level"/> are filled in only when
    /// a project's grants are listed (<c>GET api/v1/access</c>); older servers leave them out.
    /// </summary>
    public sealed record VAccessGrant(Guid PrincipalId, PrincipalKind Kind, string Name, AccessLevel Level)
    {
        /// <summary>When the grant was given or last changed, in Unix milliseconds, or null for grants from before that was recorded.</summary>
        public long? GrantedAt { get; init; }

        /// <summary>The username of whoever gave or last changed the grant, or null when not recorded.</summary>
        public string? GrantedBy { get; init; }

        /// <summary>A user's display name, or null for a group.</summary>
        public string? DisplayName { get; init; }

        /// <summary>A user who is a server admin.</summary>
        public bool IsAdmin { get; init; }

        /// <summary>A service account (<c>vx service</c>).</summary>
        public bool IsService { get; init; }

        /// <summary>A disabled user.</summary>
        public bool Disabled { get; init; }

        /// <summary>A user's last login, or for a group the latest of its members', in Unix milliseconds; null if never.</summary>
        public long? LastLoginAt { get; init; }

        /// <summary>A group's member count; 0 for a user.</summary>
        public int Members { get; init; }
    }
}
