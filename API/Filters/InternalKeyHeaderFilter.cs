using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace SurveyonApi.Filters
{
    /// <summary>
    /// Swagger 문서 내 X-Internal-Key 헤더 입력란만 제공하고, 실제 시크릿 기본값은 절대 노출하지 않는다.
    /// </summary>
    public class InternalKeyHeaderFilter : IOperationFilter
    {
        public void Apply(OpenApiOperation operation, OperationFilterContext context)
        {
            operation.Parameters ??= new List<OpenApiParameter>();

            var existingParam = operation.Parameters.FirstOrDefault(
                p => p.Name.Equals("X-Internal-Key", StringComparison.OrdinalIgnoreCase) &&
                     p.In == ParameterLocation.Header);

            if (existingParam == null)
            {
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "X-Internal-Key",
                    In = ParameterLocation.Header,
                    Required = false,
                    Schema = new OpenApiSchema { Type = "string" },
                    Description = "내부 S2S 연동 전용 헤더 (시크릿 기본값 미노출)"
                });
            }
        }
    }
}
