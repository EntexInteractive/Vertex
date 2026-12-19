// Copyright 2026 Entex Interactive

using Vertex.Core.Net.Results;

namespace Vertex.Gui.Hosting
{
    public static class ServerResults
    {
        /// <summary>
        /// The data of a successful REST call. Otherwise throws: the connection failure as is (for
        /// <see cref="ServerErrorHandler"/>), or a <see cref="HostProblemException"/> with the server's own message, which
        /// already names the fix, and its 4xx status.
        /// </summary>
        /// <param name="action">What was being done, for a failure the server didn't explain, e.g. "list users".</param>
        public static T Unwrap<T>(ServerResult<T> result, string action)
        {
            if (result.IsSuccessStatusCode && result.Data is not null) return result.Data;
            if (result.Exception is not null && result.StatusCode == 0) throw result.Exception;

            int status = result.StatusCode is >= 400 and < 500 ? result.StatusCode : StatusCodes.Status502BadGateway;
            string? message = result.Exception?.Message;
            throw new HostProblemException(string.IsNullOrWhiteSpace(message) ? $"Couldn't {action}: the server returned {result.StatusCode}." : message, status);
        }
    }
}
