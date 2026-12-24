using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace SurveyonApi.Controllers
{
    /// <summary>
    /// 운영 환경(!IsDevelopment) 전역 미처리 예외 표준 JSON 응답 창구
    ///  - [AllowAnonymous] 지정으로 AuthCheckFilter에 가로채여 401로 오인되는 현상 방지
    ///  - 스택트레이스 및 내부 예외 메시지를 클라이언트에 절대 노출하지 않음
    /// </summary>
    [ApiController]
    [AllowAnonymous]
    public class ErrorController : ControllerBase
    {
        private readonly ILogger<ErrorController> _logger;

        public ErrorController(ILogger<ErrorController> logger)
        {
            _logger = logger;
        }

        [Route("/error")]
        [ApiExplorerSettings(IgnoreApi = true)]
        public IActionResult HandleError()
        {
            var exceptionFeature = HttpContext.Features.Get<IExceptionHandlerPathFeature>();
            if (exceptionFeature?.Error != null)
            {
                _logger.LogError(
                    exceptionFeature.Error,
                    "[UnhandledException] Path={Path}",
                    exceptionFeature.Path);
            }

            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                success = "500",
                Message = "서버 내부 오류가 발생했습니다.",
                message = "서버 내부 오류가 발생했습니다."
            });
        }
    }
}

