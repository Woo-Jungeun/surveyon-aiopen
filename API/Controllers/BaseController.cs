using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using SurveyonApi.Infrastructure;
using SurveyonApi.Repositories;

namespace SurveyonApi.Controllers
{
    public class BaseController : ControllerBase
    {
        private static readonly HashSet<string> AllowedExcelExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".xlsx", ".xlsm", ".xls"
        };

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

        /// <summary>토큰 검증 시점에 신뢰 프록시 기준으로 추출된 실제 브라우저 클라이언트 IP</summary>
        protected string ResolvedClientIp => HttpContext?.Items["ClientIp"]?.ToString()?.Trim() ?? "";

        /// <summary>
        /// 마스터 계정 여부 (토큰 검증으로 확정된 GroupCode == "12345678" 또는 설정 허용 시 UserId == "onmaster").
        /// 요청 Body/Query/Header의 사칭 값은 절대 사용하지 않는다.
        /// </summary>
        protected bool IsMasterAccount
        {
            get
            {
                if (HttpContext?.Items.TryGetValue("IsMasterAccount", out var flag) == true && flag is bool b)
                {
                    return b;
                }
                var authOpts = HttpContext?.RequestServices.GetService<IOptions<AuthOptions>>()?.Value;
                bool strictOnly = authOpts?.StrictGroupCodeMasterOnly ?? false;
                return RemoteAuthValidator.IsMasterAccount(AuthenticatedUserId, AuthenticatedGroupCode, strictOnly);
            }
        }

        /// <summary>
        /// IDOR 방어용 사용자 식별자 결정:
        /// 요청 DTO의 user 필드를 삭제하거나 400으로 막지 않고 기존처럼 받되,
        /// 서버 내부 로직에서는 항상 토큰 검증으로 확정된 UserId(SYSTEM 제외)로 덮어쓴다(Override).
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

        /// <summary>
        /// 프로젝트 리소스(pro_permission) 접근 권한 검증 (Tier 3 Audit -> Enforce 무중단 스위치 지원)
        ///  - 마스터 계정(GroupCode == "12345678"), DisableAuth, 내부 SYSTEM 계정은 항상 통과
        ///  - ProjectPermissionMode == "Audit"(기본): 권한 미보유 시 경고 로그만 남기고 통과
        ///  - ProjectPermissionMode == "Enforce": 권한 미보유 시 403 Forbidden 반환
        /// </summary>
        protected async Task<IActionResult?> VerifyProjectPermissionAsync(string? projectnum, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(projectnum)) return null;

            var authOpts = HttpContext?.RequestServices.GetService<IOptions<AuthOptions>>()?.Value;
            if (authOpts == null || authOpts.DisableAuth) return null;

            string mode = (authOpts.ProjectPermissionMode ?? "Audit").Trim();
            if (string.Equals(mode, "Off", StringComparison.OrdinalIgnoreCase)) return null;

            if (IsMasterAccount) return null;

            string tokenUser = AuthenticatedUserId;
            if (string.IsNullOrEmpty(tokenUser) || string.Equals(tokenUser, "SYSTEM", StringComparison.Ordinal))
            {
                return null;
            }

            string groupPos = AuthenticatedGroupPosition;
            if (string.IsNullOrEmpty(groupPos))
            {
                var userInfo = await _mainRepository.SelectProLoginAsync(tokenUser, ct);
                groupPos = userInfo.GroupPosition;
            }
            bool allowHrc = groupPos != "일반" && groupPos != "고객";

            bool hasPerm = await _mainRepository.HasProjectPermissionAsync(tokenUser, projectnum.Trim(), allowHrc, ct);
            if (hasPerm) return null;

            var logger = HttpContext?.RequestServices.GetService<ILogger<BaseController>>();
            string path = HttpContext?.Request.Path.Value ?? "";

            if (string.Equals(mode, "Enforce", StringComparison.OrdinalIgnoreCase))
            {
                logger?.LogWarning(
                    "[ProjectPermission] Blocked unauthorized project access (Enforce): UserId={UserId} Pn={Pn} Path={Path}",
                    tokenUser, projectnum, path);
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    success = "403",
                    Message = "해당 프로젝트에 대한 접근 권한이 없습니다.",
                    message = "해당 프로젝트에 대한 접근 권한이 없습니다."
                });
            }

            logger?.LogWarning(
                "[ProjectPermissionAudit] User without explicit pro_permission accessed project (Audit mode): UserId={UserId} Pn={Pn} Path={Path}",
                tokenUser, projectnum, path);
            return null;
        }

        /// <summary>엑셀 파일 업로드 허용 확장자(.xlsx, .xlsm, .xls) 화이트리스트 검증</summary>
        protected static bool IsAllowedExcelUpload(IFormFile? file, out string errorMessage)
        {
            errorMessage = "";
            if (file == null || file.Length == 0)
            {
                errorMessage = "업로드할 엑셀 파일을 선택하세요.";
                return false;
            }

            string ext = Path.GetExtension(file.FileName ?? "") ?? "";
            if (string.IsNullOrEmpty(ext) || !AllowedExcelExtensions.Contains(ext))
            {
                errorMessage = "허용되지 않는 파일 형식입니다. 엑셀 파일(.xlsx, .xlsm, .xls)만 업로드할 수 있습니다.";
                return false;
            }

            return true;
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
                resultJson = token.ToObject<object>();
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
