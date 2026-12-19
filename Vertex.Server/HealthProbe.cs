// Copyright 2026 Entex Interactive

using System.Net;

namespace Vertex.Server
{
    /// <summary>
    /// <c>VertexServer health</c>: asks the server running in this container (or on this machine) for
    /// <see cref="Path"/> and exits 0 when it answers healthy. The Docker image's HEALTHCHECK does the same with curl (which
    /// starts faster); this is for machines without it. It speaks whatever the main port does: HTTP/2 without TLS (the port serves nothing else), HTTPS with it.
    /// </summary>
    public static class HealthProbe
    {
        /// <summary>The health endpoint, on the main port. Anonymous; answers Healthy, Degraded (Redis down) or Unhealthy.</summary>
        public const string Path = "/healthz";

        /// <summary>
        /// Probes the server on loopback.
        /// </summary>
        /// <returns>The process exit code: 0 healthy or degraded, 1 otherwise.</returns>
        public static async Task<int> RunAsync(ServerSettings settings)
        {
            // The certificate is for the public name, not 127.0.0.1; this only talks to its own machine.
            using HttpClientHandler handler = new() { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator };
            using HttpClient client = new(handler) { Timeout = TimeSpan.FromSeconds(4) };
            string scheme = settings.UseTls ? "https" : "http";
            using HttpRequestMessage request = new(HttpMethod.Get, $"{scheme}://127.0.0.1:{settings.HttpPort}{Path}")
            {
                // Without TLS the port is HTTP/2 only, and HttpClient must use it from the start (prior knowledge).
                Version = settings.UseTls ? HttpVersion.Version11 : HttpVersion.Version20,
                VersionPolicy = settings.UseTls ? HttpVersionPolicy.RequestVersionOrHigher : HttpVersionPolicy.RequestVersionExact
            };

            try
            {
                using HttpResponseMessage response = await client.SendAsync(request);
                string status = (await response.Content.ReadAsStringAsync()).Trim();
                Console.WriteLine($"{(int)response.StatusCode} {status}");
                return response.IsSuccessStatusCode ? 0 : 1;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Console.WriteLine($"No answer from {request.RequestUri}: {ex.Message}");
                return 1;
            }
        }
    }
}
