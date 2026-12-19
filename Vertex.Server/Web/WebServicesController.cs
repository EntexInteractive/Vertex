// Copyright 2026 Entex Interactive

using Microsoft.AspNetCore.Mvc;
using Vertex.Core.Data;
using Vertex.Core.Net.Responses;
using Vertex.Core.Web;
using Vertex.Server.Auth;
using Vertex.Server.Users;

namespace Vertex.Server.Web
{
    /// <summary>
    /// The Services tab in the browser, like <c>vx service</c>. Server admins only. The same routes and shapes as the
    /// desktop app's <c>Vertex.Gui/Controllers/ServicesController</c>.
    /// </summary>
    [ApiController, WebJson]
    [Route("api/services")]
    public sealed class WebServicesController : ControllerBase
    {
        private readonly ServiceAccounts _services;

        public WebServicesController(ServiceAccounts services)
        {
            _services = services;
        }

        /// <summary>
        /// Every service account and its tokens, like <c>vx service list</c>.
        /// </summary>
        [HttpGet]
        public async Task<ActionResult<IReadOnlyList<ServiceDto>>> List(CancellationToken cancellationToken)
        {
            AdminResult<IReadOnlyList<VServiceAccount>> result = await _services.ListAsync(User, cancellationToken);
            if (!result.Succeeded) return Problem(result.Error, statusCode: result.StatusCode);
            return result.Value!.OrderBy(s => s.User.Username, StringComparer.OrdinalIgnoreCase).Select(ServiceDto.From).ToList();
        }

        /// <summary>
        /// Creates a service account and its first token, like <c>vx service create</c>. The token is shown only this once.
        /// </summary>
        [HttpPost]
        public async Task<ActionResult<NewServiceTokenDto>> Create(CreateServiceDto request, CancellationToken cancellationToken)
        {
            return Token(await _services.CreateAsync(User, request.Name, request.DisplayName, request.TokenLabel, cancellationToken));
        }

        /// <summary>
        /// Makes another token for a service account, like <c>vx service token</c>. The token is shown only this once.
        /// </summary>
        [HttpPost("{name}/tokens")]
        public async Task<ActionResult<NewServiceTokenDto>> CreateToken(string name, CreateServiceTokenDto request, CancellationToken cancellationToken)
        {
            return Token(await _services.CreateTokenAsync(User, name, request.Label, cancellationToken));
        }

        /// <summary>
        /// Revokes one of a service account's tokens.
        /// </summary>
        [HttpDelete("{name}/tokens/{tokenId:guid}")]
        public async Task<ActionResult<bool>> RevokeToken(string name, Guid tokenId, CancellationToken cancellationToken)
        {
            AdminResult<bool> result = await _services.RevokeTokenAsync(User, name, tokenId, cancellationToken);
            return result.Succeeded ? true : Problem(result.Error, statusCode: result.StatusCode);
        }

        /// <summary>
        /// Revokes all of a service account's tokens. The account stays.
        /// </summary>
        [HttpDelete("{name}/tokens")]
        public async Task<ActionResult<bool>> RevokeAllTokens(string name, CancellationToken cancellationToken)
        {
            AdminResult<bool> result = await _services.RevokeAllTokensAsync(User, name, cancellationToken);
            return result.Succeeded ? true : Problem(result.Error, statusCode: result.StatusCode);
        }

        private ActionResult<NewServiceTokenDto> Token(AdminResult<ServiceTokenResponse> result)
        {
            if (!result.Succeeded) return Problem(result.Error, statusCode: result.StatusCode);
            ServiceTokenResponse token = result.Value!;
            return new NewServiceTokenDto(token.Token, token.TokenId, token.User.Username);
        }
    }
}
