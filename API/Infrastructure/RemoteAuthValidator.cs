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

        string ResolveClientIp(HttpContext httpContext);
    }

    /// <summary>
    /// 설문온 통합 로그인 토큰 원격 검증기 (AuthCheckFilter + SignalR WorkerHub 공용)
    ///  - 토큰/아이디 .Trim() 미사용 및 공백 문자(char.IsWhiteSpace) 포함 시 즉시 401 차단
    ///  - 신뢰된 프록시 검증 후 실제 클라이언트 IP 추출 → X-Client-IP 헤더로 P 서버 전달 및 HttpContext.Items["ClientIp"] 저장
    ///  - X-Internal-Key는 HTTP Header 전용(URL 쿼리스트링 무시), 사용자 토큰 존재 시 항상 사용자 토큰 검증 우선
    ///  - 캐시 키: AUTH_OK_{token}_{clientIp} (IP 변경 우회 차단)
    ///  - P 서버 응답 success == "777" && resultjson.valid == true 엄격 검증, 704/402 등 에러 코드 하위 호환 유지
    ///  - 사내 직원 전용: AllowCustomerGroup == false 시 고객 계정(99999999% 또는 H-SRT고객) 403 Forbidden 차단
    /// </summary>
    public class RemoteAuthValidator : IRemoteAuthValidator
    {
        private sealed record CachedAuthEntry(string UserId, string GroupCode, string GroupPosition, string Username);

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

        public string ResolveClientIp(HttpContext httpContext)
        {
            if (httpContext.Items.TryGetValue("ClientIp", out var existing) && existing is string s && !string.IsNullOrEmpty(s))
            {
                return s;
            }
            string ip = ExtractClientIp(httpContext, _opt.TrustedProxyPrefixes);
            httpContext.Items["ClientIp"] = ip;
            return ip;
        }

        public async Task<AuthCheckOutcome> ValidateAsync(
            HttpContext httpContext,
            string? userIdFromBody = null,
            bool allowSignalRAccessTokenQuery = false,
            CancellationToken ct = default)
        {
            // 실제 클라이언트 IP를 먼저 확정하여 컨텍스트에 보관 (타 내부 API 릴레이용)
            string clientIp = ResolveClientIp(httpContext);

            if (_opt.DisableAuth)
            {
                return new AuthCheckOutcome(true, StatusCodes.Status200OK, "777", "Auth disabled");
            }

            var request = httpContext.Request;
            var path = request.Path.Value ?? "";

            // 1. 토큰 추출 (.Trim() 미사용 — 헤더 / 쿠키 / SignalR 쿼리 지원)
            string token = ExtractRawToken(request, allowSignalRAccessTokenQuery, out bool fromQuery);

            if (fromQuery && !allowSignalRAccessTokenQuery)
            {
                if (!_opt.AllowQueryToken)
                {
                    _logger.LogWarning("[AuthCheck] Blocked query-string token on REST endpoint. Path={Path} ClientIp={ClientIp}", path, clientIp);
                    return new AuthCheckOutcome(false, StatusCodes.Status401Unauthorized, "704", "URL 쿼리스트링 토큰은 허용되지 않습니다.");
                }
                _logger.LogWarning("[AuthAudit] Query-string token detected on REST endpoint (AllowQueryToken=true). Path={Path} ClientIp={ClientIp}", path, clientIp);
            }

            // 2. X-Internal-Key 확인 (HTTP Header 전용 — URL 쿼리스트링 절대 무시!)
            //    사용자 토큰이 함께 전달된 경우에는 절대 SYSTEM으로 덮어쓰지 않고 반드시 사용자 토큰을 검증한다.
            if (string.IsNullOrEmpty(token))
            {
                string? internalKey = request.Headers[_opt.InternalKeyHeaderName].FirstOrDefault()
                    ?? request.Headers["X-Internal-Key"].FirstOrDefault();

                if (!string.IsNullOrEmpty(internalKey) &&
                    !string.IsNullOrEmpty(_opt.InternalKey) &&
                    string.Equals(internalKey, _opt.InternalKey, StringComparison.Ordinal))
                {
                    if (string.Equals(_opt.InternalKeyBypassMode, "Disabled", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogWarning("[AuthCheck] Blocked tokenless X-Internal-Key request (InternalKeyBypassMode=Disabled). Path={Path} ClientIp={ClientIp}", path, clientIp);
                        return new AuthCheckOutcome(false, StatusCodes.Status401Unauthorized, "704", "유효한 사용자 인증 토큰이 필요합니다.");
                    }

                    _logger.LogWarning("[AuthAudit] Tokenless S2S X-Internal-Key bypass allowed in Audit mode. Path={Path} ClientIp={ClientIp}", path, clientIp);
                    httpContext.Items["UserId"] = "SYSTEM";
                    httpContext.Items["GroupCode"] = "";
                    httpContext.Items["GroupPosition"] = "";
                    httpContext.Items["IsMasterAccount"] = false;
                    return new AuthCheckOutcome(true, StatusCodes.Status200OK, "777", "InternalKey OK", "SYSTEM");
                }
            }

            if (string.IsNullOrEmpty(token) || ContainsWhitespace(token))
            {
                _logger.LogWarning("AuthCheck failed: missing or whitespace-containing token. Path={Path} ClientIp={ClientIp}", path, clientIp);
                return new AuthCheckOutcome(false, StatusCodes.Status401Unauthorized, "704", "유효하지 않은 인증 토큰입니다.");
            }

            // 요청 본문 user에 공백 문자가 포함되어 있으면 즉시 401 차단 (.Trim() 미사용)
            if (!string.IsNullOrEmpty(userIdFromBody) && ContainsWhitespace(userIdFromBody))
            {
                _logger.LogWarning("AuthCheck failed: whitespace-containing userId. Path={Path} ClientIp={ClientIp}", path, clientIp);
                return new AuthCheckOutcome(false, StatusCodes.Status401Unauthorized, "704", "유효하지 않은 사용자 아이디 형식입니다.");
            }

            // 3. 인메모리 캐시 확인 (키: AUTH_OK_{token}_{clientIp} — IP 변경 우회 차단)
            string cacheKey = $"AUTH_OK_{token}_{clientIp}";
            if (_cache.TryGetValue(cacheKey, out CachedAuthEntry? cached) && cached != null)
            {
                bool cachedIsMaster = IsMasterAccount(cached.UserId, cached.GroupCode, _opt.StrictGroupCodeMasterOnly);
                if (!cachedIsMaster && !_opt.AllowCustomerGroup && IsCustomerAccount(cached.GroupCode, cached.GroupPosition, cached.Username))
                {
                    _logger.LogWarning("AuthCheck blocked customer account (cached): UserId={UserId} GroupCode={GroupCode} Path={Path}",
                        cached.UserId, cached.GroupCode, path);
                    return new AuthCheckOutcome(false, StatusCodes.Status403Forbidden, "403", "사내 직원 전용 API입니다. 고객 계정은 접근할 수 없습니다.");
                }

                httpContext.Items["UserId"] = cached.UserId;
                httpContext.Items["GroupCode"] = cached.GroupCode;
                httpContext.Items["GroupPosition"] = cached.GroupPosition;
                httpContext.Items["IsMasterAccount"] = cachedIsMaster;
                return new AuthCheckOutcome(true, StatusCodes.Status200OK, "777", "Cached OK", cached.UserId, cached.GroupCode, cached.GroupPosition);
            }

            // 4. P 서버(/login/token/validate) 원격 검증 호출
            try
            {
                var client = _httpClientFactory.CreateClient("AuthCore");
                using var req = new HttpRequestMessage(HttpMethod.Post, _opt.ValidatePath);
                var jsonContent = JsonSerializer.Serialize(new ValidateRequest { user = userIdFromBody ?? "" });
                req.Content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
                req.Headers.TryAddWithoutValidation(_opt.HeaderName, token);
                req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");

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
                        _logger.LogWarning(parseEx, "AuthCheck failed: non-JSON response from AuthCore. Path={Path} Status={StatusCode}", path, res.StatusCode);
                    }
                }

                // P 서버가 success != "777" 코드를 반환한 경우(예: "704" 토큰만료, "402" 외부 IP 차단/잠금) 코드 그대로 유지 반환
                if (resModel != null && !string.IsNullOrEmpty(resModel.Success) && resModel.Success != "777")
                {
                    int statusCode = resModel.Success == "403"
                        ? StatusCodes.Status403Forbidden
                        : StatusCodes.Status401Unauthorized;
                    string msg = !string.IsNullOrWhiteSpace(resModel.Message)
                        ? resModel.Message
                        : "인증 검증에 실패했습니다.";

                    _logger.LogWarning(
                        "AuthCheck rejected by AuthCore: Path={Path} ClientIp={ClientIp} SentClientIpHeader={SentClientIpHeader} HttpStatus={HttpStatus} Success={Success} Message={Message}",
                        path, clientIp, sendClientIpHeader, (int)res.StatusCode, resModel.Success, msg);
                    return new AuthCheckOutcome(false, statusCode, resModel.Success, msg);
                }

                // HTTP 200이어도 반드시 success == "777" AND resultjson.Valid == true 동시 확인
                if (!res.IsSuccessStatusCode || resModel == null || resModel.Success != "777" || resModel.Resultjson == null || !resModel.Resultjson.Valid)
                {
                    _logger.LogWarning(
                        "AuthCheck failed: invalid token response. Path={Path} ClientIp={ClientIp} SentClientIpHeader={SentClientIpHeader} HttpStatus={HttpStatus}",
                        path, clientIp, sendClientIpHeader, (int)res.StatusCode);
                    return new AuthCheckOutcome(false, StatusCodes.Status401Unauthorized, "704", "유효하지 않거나 만료된 인증 토큰입니다.");
                }

                string resolvedUserId = !string.IsNullOrEmpty(resModel.Resultjson.UserId)
                    ? resModel.Resultjson.UserId
                    : (userIdFromBody ?? "");
                string groupCode = resModel.Resultjson.GroupCode ?? "";
                string groupPosition = resModel.Resultjson.GroupPosition ?? "";
                string username = resModel.Resultjson.Username ?? "";
                bool isMaster = IsMasterAccount(resolvedUserId, groupCode, _opt.StrictGroupCodeMasterOnly);

                // 5. H-SRT 고객 계정(groupCode "99999999%" 또는 username/groupPosition == "H-SRT고객") 사내 전용 API 403 차단
                if (!isMaster && !_opt.AllowCustomerGroup && IsCustomerAccount(groupCode, groupPosition, username))
                {
                    _logger.LogWarning("AuthCheck blocked customer account: UserId={UserId} GroupCode={GroupCode} ClientIp={ClientIp} Path={Path}",
                        resolvedUserId, groupCode, clientIp, path);
                    return new AuthCheckOutcome(false, StatusCodes.Status403Forbidden, "403", "사내 직원 전용 API입니다. 고객 계정은 접근할 수 없습니다.");
                }

                httpContext.Items["UserId"] = resolvedUserId;
                httpContext.Items["GroupCode"] = groupCode;
                httpContext.Items["GroupPosition"] = groupPosition;
                httpContext.Items["IsMasterAccount"] = isMaster;

                _cache.Set(
                    cacheKey,
                    new CachedAuthEntry(resolvedUserId, groupCode, groupPosition, username),
                    TimeSpan.FromSeconds(Math.Max(1, _opt.CacheSeconds)));

                return new AuthCheckOutcome(true, StatusCodes.Status200OK, "777", "OK", resolvedUserId, groupCode, groupPosition);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AuthCheck exception on path={Path} (AuthCore: {Url}/{ValidatePath})", path, _opt.AuthCoreBaseUrl, _opt.ValidatePath);
                return new AuthCheckOutcome(false, StatusCodes.Status500InternalServerError, "500", "인증 서비스 연동 중 오류가 발생했습니다.");
            }
        }

        private string ExtractRawToken(HttpRequest request, bool allowSignalRAccessTokenQuery, out bool fromQuery)
        {
            fromQuery = false;

            // 1) X-Auth-Token 헤더
            if (request.Headers.TryGetValue(_opt.HeaderName, out var extractedToken))
            {
                var raw = extractedToken.ToString();
                if (!string.IsNullOrEmpty(raw)) return raw;
            }

            // 2) Authorization: Bearer <token> 헤더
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

            // 3) 설문온 통합 프론트(surveyon / surveyon-common) 쿠키 폴백 (HttpOnly=false 유지 호환)
            if (request.Cookies.TryGetValue("TOKEN", out var cookieToken) && !string.IsNullOrEmpty(cookieToken))
            {
                return cookieToken;
            }
            if (request.Cookies.TryGetValue(_opt.HeaderName, out var cookieAuthToken) && !string.IsNullOrEmpty(cookieAuthToken))
            {
                return cookieAuthToken;
            }

            // 4) SignalR WebSocket access_token 쿼리
            if (allowSignalRAccessTokenQuery && request.Query.TryGetValue("access_token", out var accessToken))
            {
                var raw = accessToken.ToString();
                if (!string.IsNullOrEmpty(raw))
                {
                    fromQuery = true;
                    return raw;
                }
            }

            // 5) 레거시 다운로드 URL 쿼리 폴백 (AllowQueryToken 스위치로 제어)
            if (request.Query.TryGetValue(_opt.HeaderName, out var qToken))
            {
                var raw = qToken.ToString();
                if (!string.IsNullOrEmpty(raw))
                {
                    fromQuery = true;
                    return raw;
                }
            }

            if (request.Query.TryGetValue("token", out var qToken2))
            {
                var raw = qToken2.ToString();
                if (!string.IsNullOrEmpty(raw))
                {
                    fromQuery = true;
                    return raw;
                }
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

        private static bool IsCustomerAccount(string? groupCode, string? groupPosition, string? username)
        {
            if (!string.IsNullOrEmpty(groupCode) && groupCode.StartsWith("99999999", StringComparison.Ordinal))
                return true;
            if (string.Equals(groupPosition?.Trim(), "H-SRT고객", StringComparison.Ordinal) ||
                string.Equals(username?.Trim(), "H-SRT고객", StringComparison.Ordinal))
                return true;
            return false;
        }

        public static bool IsMasterAccount(string? userId, string? groupCode, bool strictGroupCodeOnly = false)
        {
            if (string.Equals(groupCode?.Trim(), "12345678", StringComparison.Ordinal))
                return true;
            if (!strictGroupCodeOnly && string.Equals(userId?.Trim(), "onmaster", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        private static string ExtractClientIp(HttpContext httpContext, string[]? trustedProxyPrefixes)
        {
            string directIp = "";
            var remoteIp = httpContext.Connection.RemoteIpAddress;
            if (remoteIp != null)
            {
                if (remoteIp.IsIPv4MappedToIPv6)
                {
                    remoteIp = remoteIp.MapToIPv4();
                }
                directIp = remoteIp.ToString();
            }

            // 직접 연결된 소켓 IP가 신뢰된 리버스 프록시(루프백 또는 사내 프록시 대역)일 때만 X-Forwarded-For / X-Real-IP 신뢰
            bool isTrustedProxy = string.IsNullOrEmpty(directIp)
                               || IsLoopbackIp(directIp)
                               || IsTrustedProxyIp(directIp, trustedProxyPrefixes);

            if (isTrustedProxy)
            {
                var headers = httpContext.Request.Headers;
                string? xff = headers["X-Forwarded-For"].FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(xff))
                {
                    var firstIp = xff.Split(',')[0].Trim();
                    if (!string.IsNullOrEmpty(firstIp))
                    {
                        return NormalizeIp(firstIp);
                    }
                }

                string? realIp = headers["X-Real-IP"].FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(realIp))
                {
                    return NormalizeIp(realIp.Trim());
                }
            }

            return directIp;
        }

        private static bool IsTrustedProxyIp(string ip, string[]? prefixes)
        {
            if (string.IsNullOrEmpty(ip) || prefixes == null || prefixes.Length == 0) return false;
            foreach (var prefix in prefixes)
            {
                if (!string.IsNullOrWhiteSpace(prefix) && ip.StartsWith(prefix.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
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
