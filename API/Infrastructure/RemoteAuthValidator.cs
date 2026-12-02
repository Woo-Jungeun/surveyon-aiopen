using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace SurveyonApi.Infrastructure
{
    public sealed record AuthCheckOutcome(
        bool IsAllowed,
        int StatusCode,
        string ErrorCode,
        string Message,
        string? UserId = null,
        string? GroupCode = null,
        string? GroupPosition = null);

    public interface IRemoteAuthValidator
    {
        Task<AuthCheckOutcome> ValidateAsync(
            HttpContext httpContext,
            string? userIdFromBody = null,
            bool allowSignalRAccessTokenQuery = false,
            CancellationToken ct = default);
    }

    /// <summary>
    /// 설문온 통합 로그인 토큰 원격 검증기 (AuthCheckFilter + SignalR WorkerHub 공용)
    ///  - 토큰/아이디 .Trim() 미사용 및 공백 문자(char.IsWhiteSpace) 포함 시 즉시 401 차단
    ///  - 실제 클라이언트 IP 추출(X-Forwarded-For / X-Real-IP / RemoteIpAddress) 후 X-Client-IP 헤더로 P 서버 전달
    ///  - 캐시 키: AUTH_OK_{token}_{clientIp} (IP 변경 우회 차단)
    ///  - P 서버 응답 success == "777" && resultjson.valid == true 엄격 검증, 비-777(예: 402 외부 IP 차단) 코드 그대로 반환
    ///  - 사내 직원 전용: AllowCustomerGroup == false 시 groupCode가 "99999999"로 시작하는 고객 계정 403 Forbidden 차단
    /// </summary>
    public class RemoteAuthValidator : IRemoteAuthValidator
    {
        private sealed record CachedAuthEntry(string UserId, string GroupCode, string GroupPosition);

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IMemoryCache _cache;
        private readonly AuthOptions _opt;
        private readonly ILogger<RemoteAuthValidator> _logger;

        public RemoteAuthValidator(
            IHttpClientFactory httpClientFactory,
            IMemoryCache cache,
            IOptions<AuthOptions> opt,
            ILogger<RemoteAuthValidator> logger)
        {
            _httpClientFactory = httpClientFactory;
            _cache = cache;
            _opt = opt.Value;
            _logger = logger;
        }

        public async Task<AuthCheckOutcome> ValidateAsync(
            HttpContext httpContext,
            string? userIdFromBody = null,
            bool allowSignalRAccessTokenQuery = false,
            CancellationToken ct = default)
        {
            if (_opt.DisableAuth)
            {
                return new AuthCheckOutcome(true, StatusCodes.Status200OK, "777", "Auth disabled");
            }

            var request = httpContext.Request;
            var path = request.Path.Value ?? "";

            // 1. Internal Key 확인 (S2S 내부 서비스 간 호출)
            string? internalKey = request.Headers[_opt.InternalKeyHeaderName].FirstOrDefault()
                ?? request.Headers["X-Internal-Key"].FirstOrDefault()
                ?? request.Query["X-Internal-Key"].FirstOrDefault()
                ?? request.Query["internalKey"].FirstOrDefault();

            if (!string.IsNullOrEmpty(internalKey) &&
                !string.IsNullOrEmpty(_opt.InternalKey) &&
                string.Equals(internalKey, _opt.InternalKey, StringComparison.Ordinal))
            {
                httpContext.Items["UserId"] = "SYSTEM";
                httpContext.Items["GroupCode"] = "";
                httpContext.Items["GroupPosition"] = "";
                httpContext.Items["IsMasterAccount"] = false;
                return new AuthCheckOutcome(true, StatusCodes.Status200OK, "777", "InternalKey OK", "SYSTEM");
            }

            // 2. 토큰 추출 (.Trim() 미사용 — 공백 포함 시 즉시 401 차단)
            string token = ExtractRawToken(request, allowSignalRAccessTokenQuery);

            if (string.IsNullOrEmpty(token) || ContainsWhitespace(token))
            {
                _logger.LogWarning("AuthCheck failed: missing or whitespace-containing token. Path={Path}", path);
                return new AuthCheckOutcome(false, StatusCodes.Status401Unauthorized, "401", "유효하지 않은 인증 토큰입니다.");
            }

            // 요청 본문 user에 공백 문자가 포함되어 있으면 즉시 401 차단 (.Trim() 미사용)
            if (!string.IsNullOrEmpty(userIdFromBody) && ContainsWhitespace(userIdFromBody))
            {
                _logger.LogWarning("AuthCheck failed: whitespace-containing userId. Path={Path}", path);
                return new AuthCheckOutcome(false, StatusCodes.Status401Unauthorized, "401", "유효하지 않은 사용자 아이디 형식입니다.");
            }

            // 3. 실제 클라이언트 IP 추출 (리버스 프록시 고려)
            string clientIp = ExtractClientIp(httpContext);

            // 4. 인메모리 캐시 확인 (키: AUTH_OK_{token}_{clientIp} — IP 변경 우회 차단)
            string cacheKey = $"AUTH_OK_{token}_{clientIp}";
            if (_cache.TryGetValue(cacheKey, out CachedAuthEntry? cached) && cached != null)
            {
                bool cachedIsMaster = IsMasterAccount(cached.UserId, cached.GroupCode);
                if (!cachedIsMaster && !_opt.AllowCustomerGroup && IsCustomerGroup(cached.GroupCode))
                {
                    _logger.LogWarning("AuthCheck blocked customer group (cached): UserId={UserId} GroupCode={GroupCode} Path={Path}",
                        cached.UserId, cached.GroupCode, path);
                    return new AuthCheckOutcome(false, StatusCodes.Status403Forbidden, "403", "사내 직원 전용 API입니다. 고객 계정은 접근할 수 없습니다.");
                }

                httpContext.Items["UserId"] = cached.UserId;
                httpContext.Items["GroupCode"] = cached.GroupCode;
                httpContext.Items["GroupPosition"] = cached.GroupPosition;
                httpContext.Items["IsMasterAccount"] = cachedIsMaster;
                return new AuthCheckOutcome(true, StatusCodes.Status200OK, "777", "Cached OK", cached.UserId, cached.GroupCode, cached.GroupPosition);
            }

            // 5. P 서버(/login/token/validate) 원격 검증 호출
            try
            {
                var client = _httpClientFactory.CreateClient("AuthCore");
                using var req = new HttpRequestMessage(HttpMethod.Post, _opt.ValidatePath);
                var jsonContent = JsonSerializer.Serialize(new ValidateRequest { user = userIdFromBody ?? "" });
                req.Content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
                req.Headers.TryAddWithoutValidation(_opt.HeaderName, token);

                bool sendClientIpHeader = !string.IsNullOrEmpty(clientIp) && !IsLoopbackIp(clientIp);
                if (sendClientIpHeader)
                {
                    string ipHeaderName = string.IsNullOrWhiteSpace(_opt.ClientIpHeaderName) ? "X-Client-IP" : _opt.ClientIpHeaderName;
                    req.Headers.TryAddWithoutValidation(ipHeaderName, clientIp);
                }

                if (!string.IsNullOrEmpty(_opt.InternalKey))
                {
                    req.Headers.TryAddWithoutValidation(_opt.InternalKeyHeaderName, _opt.InternalKey);
                }

                using var res = await client.SendAsync(req, ct);
                var resString = await res.Content.ReadAsStringAsync(ct);

                AuthValidationResponse? resModel = null;
                if (!string.IsNullOrWhiteSpace(resString))
                {
                    try
                    {
                        resModel = JsonSerializer.Deserialize<AuthValidationResponse>(
                            resString,
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    }
                    catch (Exception parseEx)
                    {
                        _logger.LogWarning(parseEx, "AuthCheck failed: non-JSON response from AuthCore. Path={Path} Status={StatusCode} Body={Body}", path, res.StatusCode, resString);
                    }
                }

                // P 서버가 success != "777" 코드를 반환한 경우(예: "402" 외부 IP 차단) 해당 코드 그대로 반환
                if (resModel != null && !string.IsNullOrEmpty(resModel.Success) && resModel.Success != "777")
                {
                    int statusCode = resModel.Success == "403"
                        ? StatusCodes.Status403Forbidden
                        : StatusCodes.Status401Unauthorized;
                    string msg = !string.IsNullOrWhiteSpace(resModel.Message)
                        ? resModel.Message
                        : "인증 검증에 실패했습니다.";

                    _logger.LogWarning(
                        "AuthCheck rejected by AuthCore: Path={Path} ClientIp={ClientIp} SentClientIpHeader={SentClientIpHeader} HttpStatus={HttpStatus} Success={Success} Message={Message} Body={Body}",
                        path, clientIp, sendClientIpHeader, (int)res.StatusCode, resModel.Success, msg, resString);
                    return new AuthCheckOutcome(false, statusCode, resModel.Success, msg);
                }

                if (!res.IsSuccessStatusCode || resModel == null || resModel.Success != "777" || resModel.Resultjson == null || !resModel.Resultjson.Valid)
                {
                    _logger.LogWarning(
                        "AuthCheck failed: invalid token response. Path={Path} ClientIp={ClientIp} SentClientIpHeader={SentClientIpHeader} HttpStatus={HttpStatus} Body={Body}",
                        path, clientIp, sendClientIpHeader, (int)res.StatusCode, resString);
                    return new AuthCheckOutcome(false, StatusCodes.Status401Unauthorized, "401", "유효하지 않거나 만료된 인증 토큰입니다.");
                }

                string resolvedUserId = !string.IsNullOrEmpty(resModel.Resultjson.UserId)
                    ? resModel.Resultjson.UserId
                    : (userIdFromBody ?? "");
                string groupCode = resModel.Resultjson.GroupCode ?? "";
                string groupPosition = resModel.Resultjson.GroupPosition ?? "";
                bool isMaster = IsMasterAccount(resolvedUserId, groupCode);

                // 6. 고객 계정(groupCode가 "99999999"로 시작) 전면 차단 (마스터 계정 onmaster / 12345678 은 항상 통과)
                if (!isMaster && !_opt.AllowCustomerGroup && IsCustomerGroup(groupCode))
                {
                    _logger.LogWarning("AuthCheck blocked customer group: UserId={UserId} GroupCode={GroupCode} ClientIp={ClientIp} Path={Path}",
                        resolvedUserId, groupCode, clientIp, path);
                    return new AuthCheckOutcome(false, StatusCodes.Status403Forbidden, "403", "사내 직원 전용 API입니다. 고객 계정은 접근할 수 없습니다.");
                }

                httpContext.Items["UserId"] = resolvedUserId;
                httpContext.Items["GroupCode"] = groupCode;
                httpContext.Items["GroupPosition"] = groupPosition;
                httpContext.Items["IsMasterAccount"] = isMaster;

                _cache.Set(
                    cacheKey,
                    new CachedAuthEntry(resolvedUserId, groupCode, groupPosition),
                    TimeSpan.FromSeconds(Math.Max(1, _opt.CacheSeconds)));

                return new AuthCheckOutcome(true, StatusCodes.Status200OK, "777", "OK", resolvedUserId, groupCode, groupPosition);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AuthCheck exception on path={Path} (AuthCore: {Url}/{ValidatePath})", path, _opt.AuthCoreBaseUrl, _opt.ValidatePath);
                return new AuthCheckOutcome(false, StatusCodes.Status500InternalServerError, "500", "인증 서비스 연동 중 오류가 발생했습니다.");
            }
        }

        private string ExtractRawToken(HttpRequest request, bool allowSignalRAccessTokenQuery)
        {
            if (request.Headers.TryGetValue(_opt.HeaderName, out var extractedToken))
            {
                var raw = extractedToken.ToString();
                if (!string.IsNullOrEmpty(raw)) return raw;
            }

            if (request.Headers.TryGetValue("Authorization", out var authHeader))
            {
                var raw = authHeader.ToString();
                if (!string.IsNullOrEmpty(raw))
                {
                    return raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                        ? raw.Substring("Bearer ".Length)
                        : raw;
                }
            }

            if (request.Query.TryGetValue(_opt.HeaderName, out var qToken))
            {
                var raw = qToken.ToString();
                if (!string.IsNullOrEmpty(raw)) return raw;
            }

            if (request.Query.TryGetValue("token", out var qToken2))
            {
                var raw = qToken2.ToString();
                if (!string.IsNullOrEmpty(raw)) return raw;
            }

            if (allowSignalRAccessTokenQuery && request.Query.TryGetValue("access_token", out var accessToken))
            {
                var raw = accessToken.ToString();
                if (!string.IsNullOrEmpty(raw)) return raw;
            }

            return "";
        }

        private static bool ContainsWhitespace(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                if (char.IsWhiteSpace(value[i])) return true;
            }
            return false;
        }

        private static bool IsCustomerGroup(string? groupCode)
            => !string.IsNullOrEmpty(groupCode) && groupCode.StartsWith("99999999", StringComparison.Ordinal);

        public static bool IsMasterAccount(string? userId, string? groupCode)
            => string.Equals(groupCode?.Trim(), "12345678", StringComparison.Ordinal) ||
               string.Equals(userId?.Trim(), "onmaster", StringComparison.OrdinalIgnoreCase);

        private static string ExtractClientIp(HttpContext httpContext)
        {
            var headers = httpContext.Request.Headers;

            // 1) X-Forwarded-For (리버스 프록시 / IIS ARR / Nginx 최앞단 실제 클라이언트 IP)
            string? xff = headers["X-Forwarded-For"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(xff))
            {
                var firstIp = xff.Split(',')[0].Trim();
                if (!string.IsNullOrEmpty(firstIp))
                {
                    return NormalizeIp(firstIp);
                }
            }

            // 2) X-Real-IP
            string? realIp = headers["X-Real-IP"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(realIp))
            {
                return NormalizeIp(realIp.Trim());
            }

            // 3) 직접 연결 RemoteIpAddress
            var remoteIp = httpContext.Connection.RemoteIpAddress;
            if (remoteIp != null)
            {
                if (remoteIp.IsIPv4MappedToIPv6)
                {
                    remoteIp = remoteIp.MapToIPv4();
                }
                return remoteIp.ToString();
            }

            return "";
        }

        private static string NormalizeIp(string rawIp)
        {
            if (IPAddress.TryParse(rawIp, out var ip))
            {
                if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                return ip.ToString();
            }
            return rawIp;
        }

        private static bool IsLoopbackIp(string? rawIp)
        {
            if (string.IsNullOrWhiteSpace(rawIp)) return false;
            if (string.Equals(rawIp, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
            if (IPAddress.TryParse(rawIp, out var ip))
            {
                if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                return IPAddress.IsLoopback(ip);
            }
            return false;
        }
    }
}

