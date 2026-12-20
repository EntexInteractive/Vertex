// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Interfaces;
using Vertex.Core.Net.Requests;
using Vertex.Core.Net.Responses;
using Vertex.Core.Web;
using Vertex.Gui.Hosting;

namespace Vertex.Gui.Controllers
{
    /// <summary>
    /// The Services tab, like <c>vx service</c>: service accounts and their tokens. Server admins only (the server checks).
    /// </summary>
    [ApiController]
    [Route("api/services")]
    public sealed class ServicesController(ServerSession session) : ControllerBase
    {
        /// <summary>
        /// Every service account and its tokens, like <c>vx service list</c>.
        /// </summary>
        [HttpGet]
        public async Task<IReadOnlyList<ServiceDto>> List(CancellationToken cancellationToken)
        {
            using ServicesInterface services = Connect();
            IReadOnlyList<VServiceAccount> result = ServerResults.Unwrap(await services.ListServicesAsync(cancellationToken), "list service accounts");
            return result.OrderBy(s => s.User.Username, StringComparer.OrdinalIgnoreCase).Select(ServiceDto.From).ToList();
        }

        /// <summary>
        /// Creates a service account and its first token, like <c>vx service create</c>. The token is shown only this once.
        /// </summary>
        [HttpPost]
        public async Task<NewServiceTokenDto> Create(CreateServiceDto request, CancellationToken cancellationToken)
        {
            using ServicesInterface services = Connect();
            CreateServiceRequest create = new(request.Name?.Trim() ?? string.Empty, request.DisplayName, request.TokenLabel);
            return Token(ServerResults.Unwrap(await services.CreateServiceAsync(create, cancellationToken), "create the service account"));
        }

        /// <summary>
        /// Makes another token for a service account, like <c>vx service token</c>. The token is shown only this once.
        /// </summary>
        [HttpPost("{name}/tokens")]
        public async Task<NewServiceTokenDto> CreateToken(string name, CreateServiceTokenDto request, CancellationToken cancellationToken)
        {
            using ServicesInterface services = Connect();
            return Token(ServerResults.Unwrap(await services.CreateTokenAsync(name, new CreateServiceTokenRequest(request.Label), cancellationToken), "make a token"));
        }

        /// <summary>
        /// Revokes one of a service account's tokens.
        /// </summary>
        [HttpDelete("{name}/tokens/{tokenId:guid}")]
        public async Task<bool> RevokeToken(string name, Guid tokenId, CancellationToken cancellationToken)
        {
            using ServicesInterface services = Connect();
            return ServerResults.Unwrap(await services.RevokeTokenAsync(name, tokenId, cancellationToken), "revoke the token");
        }

        /// <summary>
        /// Revokes all of a service account's tokens. The account stays.
        /// </summary>
        [HttpDelete("{name}/tokens")]
        public async Task<bool> RevokeAllTokens(string name, CancellationToken cancellationToken)
        {
            using ServicesInterface services = Connect();
            return ServerResults.Unwrap(await services.RevokeAllTokensAsync(name, cancellationToken), "revoke the tokens");
        }

        private static NewServiceTokenDto Token(ServiceTokenResponse response)
        {
            return new NewServiceTokenDto(response.Token, response.TokenId, response.User.Username);
        }

        private ServicesInterface Connect()
        {
            return session.Connect((server, token) => new ServicesInterface(server, token));
        }
    }
}
