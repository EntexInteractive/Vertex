// Copyright 2026 Entex Interactive

using EntexInteractive.Extensions;

namespace Vertex.Core.Data
{
    /// <summary>
    /// A login or service token, without the secret: the server keeps only its hash.
    /// </summary>
    public class VToken
    {
        /// <summary>
        /// The token's id, used to revoke it.
        /// </summary>
        public Guid Id { get; }

        /// <summary>
        /// Its label: the device for a login, what it's for (e.g. "github mirror") for a service token.
        /// </summary>
        public string Name { get; }

        public UnixTime CreatedAt { get; }

        public UnixTime LastUsedAt { get; }

        [JsonConstructor]
        public VToken(Guid id, string name, long createdAt, long lastUsedAt)
        {
            Id = id;
            Name = name;
            CreatedAt = UnixTime.FromMilliseconds(createdAt);
            LastUsedAt = UnixTime.FromMilliseconds(lastUsedAt);
        }
    }

    /// <summary>
    /// A service account and its tokens, as listed by GET /api/v1/services.
    /// </summary>
    public sealed record VServiceAccount(VUser User, IReadOnlyList<VToken> Tokens);
}
