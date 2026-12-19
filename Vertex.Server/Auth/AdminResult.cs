// Copyright 2026 Entex Interactive

namespace Vertex.Server.Auth
{
    /// <summary>
    /// The outcome of an admin action shared by the REST API and the web UI: the value, or the status code and a
    /// message naming the fix.
    /// </summary>
    public sealed record AdminResult<T>(int StatusCode, string? Error, T? Value)
    {
        public bool Succeeded => Error is null;

        public static AdminResult<T> Ok(T value, int statusCode = StatusCodes.Status200OK)
        {
            return new AdminResult<T>(statusCode, null, value);
        }

        public static AdminResult<T> Fail(int statusCode, string error)
        {
            return new AdminResult<T>(statusCode, error, default);
        }
    }
}
