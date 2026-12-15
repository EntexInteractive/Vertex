// Copyright 2026 Entex Interactive

using EntexInteractive.Extensions;

namespace Vertex.Core.Data
{
    public class VProject
    {
        /// <summary>
        /// The project unique indentifer.
        /// </summary>
        public Guid Id { get; } = Guid.NewGuid();

        /// <summary>
        /// The time the project was created.
        /// </summary>
        public UnixTime CreatedAt { get; } = UnixTime.Now;

        /// <summary>
        /// The project name.
        /// </summary>
        public string Name { get; set; }

        /// <summary>
        /// The <see cref="VUser"/> that created the project.
        /// </summary>
        public Guid OwnerId { get; set; }

        /// <summary>
        /// The branch created with the project (usually <c>main</c>). It can only be deleted as the project's last
        /// branch, and deleting it deletes the project. Null from a server older than this field.
        /// </summary>
        public Guid? DefaultBranchId { get; set; }

        public VProject(string name, Guid ownerId)
        {
            Name = name;
            OwnerId = ownerId;
        }

        [JsonConstructor]
        public VProject(Guid id, long createdAt, string name, Guid ownerId, Guid? defaultBranchId)
        {
            Id = id;
            CreatedAt = UnixTime.FromMilliseconds(createdAt);
            Name = name;
            OwnerId = ownerId;
            DefaultBranchId = defaultBranchId;
        }
    }
}
