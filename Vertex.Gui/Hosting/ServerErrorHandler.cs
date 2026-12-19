// Copyright 2026 Entex Interactive

using Grpc.Core;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Vertex.Workspaces;
using Vertex.Core.Net;

namespace Vertex.Gui.Hosting
{
    /// <summary>
    /// Turns exceptions from controllers into ProblemDetails whose <c>detail</c> the UI shows as is: one line that says
    /// what went wrong and what fixes it, the same wording the CLI uses (see <c>Vertex.Cli/Net/ServerErrors.cs</c>).
    /// </summary>
    public sealed class ServerErrorHandler(ServerSession session, IProblemDetailsService problems, ILogger<ServerErrorHandler> logger) : IExceptionHandler
    {
        public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
        {
            (int status, string detail) = Describe(exception, session);
            if (status >= 500) logger.LogError(exception, "{Method} {Path} failed", context.Request.Method, context.Request.Path);

            context.Response.StatusCode = status;
            return await problems.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = context,
                Exception = exception,
                ProblemDetails = new ProblemDetails { Status = status, Detail = detail }
            });
        }
        /// <summary>
        /// Where an interrupted switch left the changes it put aside, as a sentence to append, or empty.
        /// </summary>
        public static string Kept(SwitchIncompleteException incomplete)
        {
            if (incomplete.StashId is int id) return $" Your changes are in stash {id}; restore it once the files are updated.";
            if (incomplete.ShelfNumber is long number) return $" Your changes are in shelf {number}; unshelve it to bring them back.";
            return string.Empty;
        }


        /// <summary>
        /// The status code and one-line message for a failure, also used for operations that run in the background.
        /// </summary>
        public static (int Status, string Detail) Describe(Exception exception, ServerSession session)
        {
            string server = session.Server;
            string notLoggedIn = $"Not logged in to {server}. Log in, or run '{session.LoginCommand}'.";
            switch (exception)
            {
                case HostProblemException problem:
                    return (problem.StatusCode, problem.Message);
                case SwitchIncompleteException incomplete when incomplete.InnerException is not null:
                    (int status, string detail) = Describe(incomplete.InnerException, session);
                    return (status, $"{detail} The workspace is on '{incomplete.Branch}' now; sync to finish updating its files.{Kept(incomplete)}");
                case InvalidOperationException or ArgumentException or IOException:
                    return (StatusCodes.Status409Conflict, exception.Message);
                case NotLoggedInException:
                case RpcException { StatusCode: StatusCode.Unauthenticated }:
                    return (StatusCodes.Status401Unauthorized, notLoggedIn);
                case RpcException { StatusCode: StatusCode.PermissionDenied } denied:
                    return (StatusCodes.Status403Forbidden, string.IsNullOrWhiteSpace(denied.Status.Detail) ? "You don't have access to do that." : denied.Status.Detail);
                case RpcException { StatusCode: StatusCode.Unimplemented }:
                    return (StatusCodes.Status501NotImplemented, $"The server at {server} is older than this app and can't do that yet. Update the server.");
                case RpcException { StatusCode: StatusCode.FailedPrecondition or StatusCode.InvalidArgument or StatusCode.NotFound or StatusCode.AlreadyExists } rpc
                    when !string.IsNullOrWhiteSpace(rpc.Status.Detail):
                    return (StatusCodes.Status409Conflict, rpc.Status.Detail);
                case RpcException { StatusCode: StatusCode.Unavailable } rpc when rpc.Status.DebugException is null && !string.IsNullOrWhiteSpace(rpc.Status.Detail):
                    return (StatusCodes.Status503ServiceUnavailable, $"{rpc.Status.Detail} Try again.");
                case RpcException { StatusCode: StatusCode.Unavailable }:
                case HttpRequestException:
                    return (StatusCodes.Status502BadGateway, $"Can't reach the server at {server}. Check the address, or run 'vx info'.");
                case OperationCanceledException:
                    return (499, "The request was canceled.");
                default:
                    return (StatusCodes.Status500InternalServerError, "Something went wrong in the desktop app. Its log has the details.");
            }
        }
    }
}
