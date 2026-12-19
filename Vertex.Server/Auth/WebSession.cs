// Copyright 2026 Entex Interactive

namespace Vertex.Server.Auth
{
    /// <summary>
    /// How the web UI stays logged in when the server serves it to a browser: the login's token in an HttpOnly cookie
    /// the page's script can't read, honored only on calls that carry <see cref="ClientHeader"/> (see
    /// <see cref="TokenAuthenticationHandler"/>).
    /// </summary>
    public static class WebSession
    {
        public const string CookieName = "vx_session";

        /// <summary>The header the web UI sends on every call to the server's <c>/api</c> routes.</summary>
        public const string ClientHeader = "X-Vertex-Client";

        /// <summary>
        /// Sets the cookie for <paramref name="token"/>. It lives as long as an unused login does, and is set again on
        /// every page load, so a login in regular use never runs out.
        /// </summary>
        public static void SetCookie(HttpResponse response, string token)
        {
            response.Cookies.Append(CookieName, token, Options(response.HttpContext.Request, AccessTokens.IdleLifetime));
        }

        public static void DeleteCookie(HttpResponse response)
        {
            response.Cookies.Delete(CookieName, Options(response.HttpContext.Request, null));
        }

        private static CookieOptions Options(HttpRequest request, TimeSpan? maxAge)
        {
            return new CookieOptions
            {
                HttpOnly = true,
                Secure = request.IsHttps,
                SameSite = SameSiteMode.Strict,
                Path = "/",
                MaxAge = maxAge,
                IsEssential = true
            };
        }
    }
}
