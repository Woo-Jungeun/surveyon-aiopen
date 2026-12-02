using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using SurveyonApi.Infrastructure;
using SurveyonApi.Repositories;

namespace SurveyonApi.Controllers
{
    public class BaseController : ControllerBase
    {
        protected readonly IMainRepository _mainRepository;

        public BaseController(IMainRepository mainRepository)
        {
            _mainRepository = mainRepository;
        }

        /// <summary>토큰 검증으로 확정된 사용자 ID (1순위 신뢰)</summary>
        protected string AuthenticatedUserId => HttpContext?.Items["UserId"]?.ToString()?.Trim() ?? "";

        /// <summary>토큰 검증으로 확정된 소속 그룹 코드</summary>
        protected string AuthenticatedGroupCode => HttpContext?.Items["GroupCode"]?.ToString()?.Trim() ?? "";

        /// <summary>토큰 검증으로 확정된 직급/그룹 포지션</summary>
        protected string AuthenticatedGroupPosition => HttpContext?.Items["GroupPosition"]?.ToString()?.Trim() ?? "";

        /// <summary>
        /// 마스터 계정 여부 (토큰 검증으로 확정된 GroupCode == "12345678" 또는 UserId == "onmaster").
        /// 요청 Body/Query/Header의 사칭 값은 절대 사용하지 않는다.
        /// </summary>
        protected bool IsMasterAccount =>
            RemoteAuthValidator.IsMasterAccount(AuthenticatedUserId, AuthenticatedGroupCode);

        /// <summary>
        /// IDOR 방어용 사용자 식별자 결정:
        /// 토큰 검증으로 확정된 UserId(SYSTEM 제외)가 있으면 요청 Body/Query/Header 값보다 무조건 1순위로 신뢰한다.
        /// 내부 S2S 호출(SYSTEM) 등 토큰 사용자가 없는 경우에만 fallbackUser를 사용한다.
        /// </summary>
        protected string ResolveEffectiveUser(string? fallbackUser = null)
        {
            string tokenUser = AuthenticatedUserId;
            if (!string.IsNullOrEmpty(tokenUser) && !string.Equals(tokenUser, "SYSTEM", StringComparison.Ordinal))
            {
                return tokenUser;
            }
            return fallbackUser?.Trim() ?? "";
        }

        protected async Task<IActionResult> ReturnError(string code, string? message = null, string lang = "ko")
        {
            var errorInfo = await _mainRepository.GetErrorCodeAsync(code, lang, HttpContext.RequestAborted);

            if (errorInfo != null)
            {
                return StatusCode(errorInfo.HttpStatus, new 
                { 
                    success = errorInfo.success, 
                    Message = message ?? errorInfo.Message 
                });
            }

            // DB에 코드가 없을 경우 기본 오류 반환
            return StatusCode(500, new 
            { 
                success = code, 
                Message = message ?? "알 수 없는 오류가 발생했습니다." 
            });
        }

        protected async Task<IActionResult> ReturnResponse(string code, object? data = null, string lang = "ko")
        {
            var info = await _mainRepository.GetErrorCodeAsync(code, lang, HttpContext.RequestAborted);

            object? resultJson = data;

            if (data is JToken token)
            {
                resultJson = token.ToObject<object>(); // ⭐ 이게 핵심
            }
            if (info != null)
            {
                return StatusCode(info.HttpStatus, new 
                { 
                    success = info.success, 
                    Message = info.Message,
                    resultjson = resultJson
                });
            }

            // DB에 코드가 없을 경우 기본 성공(200)으로 처리하되 메시지는 없음
            return Ok(new 
            { 
                success = code, 
                Message = "메시지를 찾을 수 없습니다.",
                resultjson = resultJson
            });
        }
    }
}
