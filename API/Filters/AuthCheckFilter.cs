using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using System.Text;
using System.Text.Json;
using SurveyonApi.Infrastructure;

namespace SurveyonApi.Filters
{
    public class AuthCheckFilter : IAsyncAuthorizationFilter
    {
        private readonly IRemoteAuthValidator _validator;

        public AuthCheckFilter(IRemoteAuthValidator validator)
        {
            _validator = validator;
        }

        public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
        {
            if (HttpMethods.IsOptions(context.HttpContext.Request.Method))
                return;

            var path = context.HttpContext.Request.Path.Value ?? "";
            if (path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/health", StringComparison.OrdinalIgnoreCase))
                return;

            if (context.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any())
                return;

            var userIdFromBody = await ResolveUserIdFromBodyAsync(context);
            var outcome = await _validator.ValidateAsync(
                context.HttpContext,
                userIdFromBody,
                allowSignalRAccessTokenQuery: false,
                ct: context.HttpContext.RequestAborted);

            if (!outcome.IsAllowed)
            {
                context.Result = new ObjectResult(new
                {
                    success = outcome.ErrorCode,
                    Message = outcome.Message,
                    ErrorCode = outcome.ErrorCode
                })
                {
                    StatusCode = outcome.StatusCode
                };
            }
        }

        private static async Task<string> ResolveUserIdFromBodyAsync(AuthorizationFilterContext context)
        {
            if (!HttpMethods.IsPost(context.HttpContext.Request.Method)) return string.Empty;
            try
            {
                context.HttpContext.Request.EnableBuffering();
                context.HttpContext.Request.Body.Position = 0;
                using var reader = new StreamReader(context.HttpContext.Request.Body, Encoding.UTF8, false, 1024, true);
                var body = await reader.ReadToEndAsync(context.HttpContext.RequestAborted);
                context.HttpContext.Request.Body.Position = 0;
                if (string.IsNullOrWhiteSpace(body)) return string.Empty;
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return string.Empty;
                if (doc.RootElement.TryGetProperty("user", out var p)) return p.GetString() ?? string.Empty;
                return string.Empty;
            }
            catch { return string.Empty; }
        }
    }
}
