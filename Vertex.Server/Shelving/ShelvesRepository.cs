// Copyright 2026 Entex Interactive

using System.Diagnostics;
using Dapper;
using Npgsql;
using NpgsqlTypes;
using Vertex.Server.Database;
using Vertex.Server.Events;
using Vertex.Server.Telemetry;

namespace Vertex.Server.Shelving
{
    /// <summary>
    /// One file in a shelf. <see cref="Action"/> is 0 (created), 1 (modified), 2 (deleted, no <see cref="FileId"/>) or
    /// 3 (moved from <see cref="PreviousPath"/>).
    /// </summary>
    public sealed record ShelfFileRow(string PathKey, string Path, short Action, string? PreviousPath, string? BaseFileId, string? FileId, long Size);

    /// <summary>
    /// A shelf, with who made it and on which branch.
    /// </summary>
    public sealed record ShelfRow(long Id, long Number, Guid BranchId, string Branch, Guid UserId, string Username, string? DisplayName, Guid WorkspaceId, string Host,
        string? Message, int Files, long CreatedAt);

    /// <summary>
    /// The shelves of each project (<c>shelves.shelves</c> and <c>shelves.files</c>).
    /// </summary>
    public class ShelvesRepository
    {
        private const string ShelfColumns = "s.id, s.number, s.branch_id, b.name AS branch, s.user_id, u.username, u.display_name, s.workspace_id, s.host, s.message, s.files, s.created_at";
        private const string ShelfJoins = "FROM shelves.shelves s JOIN branches.branches b ON b.id = s.branch_id JOIN auth.users u ON u.id = s.user_id";

        private readonly PostgresDatabase _database;

        public ShelvesRepository(PostgresDatabase database)
        {
            _database = database;
        }

        /// <summary>
        /// Records a shelf with its files and the <c>shelf.created</c> event in one transaction.
        /// </summary>
        /// <remarks>
        /// The next shelf number comes from the project's counters row, which also serializes the event seq; the row is
        /// held for two round trips (the number, then the writes) and the commit.
        /// </remarks>
        /// <returns>The shelf's number and the project's event seq after its event.</returns>
        public async Task<(long Number, long EventSeq)> CreateAsync(Guid projectId, Guid branchId, Guid userId, Guid workspaceId, string host, string? message,
            IReadOnlyList<ShelfFileRow> files, CancellationToken ct)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            await connection.OpenAsync(ct);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);

            long number;
            await using (NpgsqlCommand numberCommand = new("UPDATE projects.counters SET shelf_counter = shelf_counter + 1 WHERE project_id = @ProjectId RETURNING shelf_counter;",
                             connection, transaction))
            {
                numberCommand.Parameters.Add(new NpgsqlParameter<Guid>("ProjectId", projectId));
                using (VertexMetrics.Time(VertexMetrics.ProjectLockWait, "operation", "shelve"))
                    number = (long)(await numberCommand.ExecuteScalarAsync(ct))!;
            }

            long locked = Stopwatch.GetTimestamp();
            long eventSeq = 0;
            await using (NpgsqlBatch write = new(connection, transaction) { Timeout = History.RevisionsRepository.WriteTimeout })
            {
                // The shelf and its files in one statement; arrays and unnest write every row at once.
                NpgsqlBatchCommand insert = new(
                    "WITH s AS (INSERT INTO shelves.shelves (project_id, number, branch_id, user_id, workspace_id, host, message, files, created_at) " +
                    "VALUES (@ProjectId, @Number, @BranchId, @UserId, @WorkspaceId, @Host, @Message, @Files, @CreatedAt) RETURNING id) " +
                    "INSERT INTO shelves.files (shelf_id, path_key, path, action, previous_path, base_file_id, file_id, size) " +
                    "SELECT s.id, t.path_key, t.path, t.action, t.previous_path, t.base_file_id, t.file_id, t.size FROM s, " +
                    "unnest(@Keys::TEXT[], @Paths::TEXT[], @Actions::SMALLINT[], @PreviousPaths::TEXT[], @BaseFileIds::TEXT[], @FileIds::TEXT[], @Sizes::BIGINT[]) " +
                    "AS t(path_key, path, action, previous_path, base_file_id, file_id, size);");
                insert.Parameters.Add(new NpgsqlParameter<Guid>("ProjectId", projectId));
                insert.Parameters.Add(new NpgsqlParameter<long>("Number", number));
                insert.Parameters.Add(new NpgsqlParameter<Guid>("BranchId", branchId));
                insert.Parameters.Add(new NpgsqlParameter<Guid>("UserId", userId));
                insert.Parameters.Add(new NpgsqlParameter<Guid>("WorkspaceId", workspaceId));
                insert.Parameters.Add(new NpgsqlParameter<string>("Host", host));
                insert.Parameters.Add(new NpgsqlParameter("Message", NpgsqlDbType.Text) { Value = (object?)message ?? DBNull.Value });
                insert.Parameters.Add(new NpgsqlParameter<int>("Files", files.Count));
                insert.Parameters.Add(new NpgsqlParameter<long>("CreatedAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                insert.Parameters.Add(new NpgsqlParameter<string[]>("Keys", files.Select(f => f.PathKey).ToArray()));
                insert.Parameters.Add(new NpgsqlParameter<string[]>("Paths", files.Select(f => f.Path).ToArray()));
                insert.Parameters.Add(new NpgsqlParameter<short[]>("Actions", files.Select(f => f.Action).ToArray()));
                insert.Parameters.Add(new NpgsqlParameter("PreviousPaths", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = files.Select(f => f.PreviousPath).ToArray() });
                insert.Parameters.Add(new NpgsqlParameter("BaseFileIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = files.Select(f => f.BaseFileId).ToArray() });
                insert.Parameters.Add(new NpgsqlParameter("FileIds", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = files.Select(f => f.FileId).ToArray() });
                insert.Parameters.Add(new NpgsqlParameter<long[]>("Sizes", files.Select(f => f.Size).ToArray()));
                write.BatchCommands.Add(insert);

                write.BatchCommands.Add(EventStore.CreateAppendCommand(projectId,
                    new NewEvent(EventTypes.ShelfCreated, branchId, userId, workspaceId, host, new ShelfPayload(number, message, files.Count, userId))));

                await using NpgsqlDataReader reader = await write.ExecuteReaderAsync(ct);
                do
                {
                    while (await reader.ReadAsync(ct)) eventSeq = reader.GetInt64(0);
                } while (await reader.NextResultAsync(ct));
            }

            long commit = Stopwatch.GetTimestamp();
            await transaction.CommitAsync(ct);
            long done = Stopwatch.GetTimestamp();
            VertexMetrics.CommitDuration.Record(Stopwatch.GetElapsedTime(commit, done).TotalSeconds, VertexMetrics.Tag("operation", "shelve"));
            VertexMetrics.ProjectLockHeld.Record(Stopwatch.GetElapsedTime(locked, done).TotalSeconds, VertexMetrics.Tag("operation", "shelve"));
            return (number, eventSeq);
        }

        /// <summary>
        /// A project's shelf by number, or null when there is none.
        /// </summary>
        public async Task<ShelfRow?> GetAsync(Guid projectId, long number, CancellationToken ct)
        {
            const string sql = "SELECT " + ShelfColumns + " " + ShelfJoins + " WHERE s.project_id = @ProjectId AND s.number = @Number;";
            await using NpgsqlConnection connection = _database.CreateConnection();
            return await connection.QuerySingleOrDefaultAsync<ShelfRow>(new CommandDefinition(sql, new { ProjectId = projectId, Number = number }, cancellationToken: ct));
        }

        /// <summary>
        /// Up to <paramref name="limit"/> of a project's shelves numbered below <paramref name="beforeNumber"/>, newest
        /// first: everyone's, or only <paramref name="userId"/>'s.
        /// </summary>
        public async Task<IReadOnlyList<ShelfRow>> ListAsync(Guid projectId, Guid? userId, long beforeNumber, int limit, CancellationToken ct)
        {
            const string sql = "SELECT " + ShelfColumns + " " + ShelfJoins + " WHERE s.project_id = @ProjectId AND s.number < @Before " +
                               "AND (CAST(@UserId AS UUID) IS NULL OR s.user_id = @UserId) ORDER BY s.number DESC LIMIT @Limit;";
            await using NpgsqlConnection connection = _database.CreateConnection();
            return (await connection.QueryAsync<ShelfRow>(new CommandDefinition(sql, new { ProjectId = projectId, UserId = userId, Before = beforeNumber, Limit = limit },
                cancellationToken: ct))).ToReadOnly();
        }

        /// <summary>
        /// One page, ordered by path key, of a shelf's files after <paramref name="cursor"/>.
        /// </summary>
        public async Task<IReadOnlyList<ShelfFileRow>> GetFilesAsync(long shelfId, string cursor, int limit, CancellationToken ct)
        {
            const string sql = "SELECT path_key, path, action, previous_path, base_file_id, file_id, size FROM shelves.files " +
                               "WHERE shelf_id = @ShelfId AND path_key > @Cursor ORDER BY path_key LIMIT @Limit;";
            await using NpgsqlConnection connection = _database.CreateConnection();
            return (await connection.QueryAsync<ShelfFileRow>(new CommandDefinition(sql, new { ShelfId = shelfId, Cursor = cursor, Limit = limit }, cancellationToken: ct))).ToReadOnly();
        }

        /// <summary>
        /// Deletes a shelf and records <c>shelf.deleted</c> in one transaction.
        /// </summary>
        /// <returns>The project's event seq after the event, or null when the shelf was already gone.</returns>
        public async Task<long?> DeleteAsync(Guid projectId, ShelfRow shelf, Guid userId, CancellationToken ct)
        {
            await using NpgsqlConnection connection = _database.CreateConnection();
            await connection.OpenAsync(ct);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
            await EventStore.LockProjectAsync(connection, transaction, projectId, "shelf_delete", ct);

            int deleted = await connection.ExecuteAsync(new CommandDefinition("DELETE FROM shelves.shelves WHERE id = @Id;", new { shelf.Id }, transaction,
                commandTimeout: History.RevisionsRepository.WriteTimeout, cancellationToken: ct));
            if (deleted == 0) return null;

            long seq = await EventStore.AppendAsync(connection, transaction, projectId,
                new NewEvent(EventTypes.ShelfDeleted, shelf.BranchId, userId, null, null, new ShelfPayload(shelf.Number, shelf.Message, shelf.Files, shelf.UserId)), ct);
            await transaction.CommitAsync(ct);
            return seq;
        }
    }
}
