// Copyright 2026 Entex Interactive

using Vertex.Core.Data;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Core.Net.Results;

namespace Vertex.Core.Net.Interfaces
{
    /// <summary>
    /// Service accounts and their tokens (server admins only).
    /// </summary>
    public sealed class ServicesInterface(string url, string? token = null) : BaseInterface(url, token)
    {
        public Task<ServerResult<IReadOnlyList<VServiceAccount>>> ListServicesAsync(CancellationToken ct = default)
        {
            return SendAsync<IReadOnlyList<VServiceAccount>>(HttpMethod.Get, "api/v1/services", cancellationToken: ct);
        }

        public Task<ServerResult<ServiceTokenResponse>> CreateServiceAsync(CreateServiceRequest request, CancellationToken ct = default)
        {
            return SendAsync<ServiceTokenResponse>(HttpMethod.Post, "api/v1/services", request, ct);
        }

        public Task<ServerResult<ServiceTokenResponse>> CreateTokenAsync(string name, CreateServiceTokenRequest request, CancellationToken ct = default)
        {
            return SendAsync<ServiceTokenResponse>(HttpMethod.Post, $"api/v1/services/{Uri.EscapeDataString(name)}/tokens", request, ct);
        }

        public Task<ServerResult<bool>> RevokeTokenAsync(string name, Guid tokenId, CancellationToken ct = default)
        {
            return SendAsync<bool>(HttpMethod.Delete, $"api/v1/services/{Uri.EscapeDataString(name)}/tokens/{tokenId}", cancellationToken: ct);
        }

        public Task<ServerResult<bool>> RevokeAllTokensAsync(string name, CancellationToken ct = default)
        {
            return SendAsync<bool>(HttpMethod.Delete, $"api/v1/services/{Uri.EscapeDataString(name)}/tokens", cancellationToken: ct);
        }
    }
}
