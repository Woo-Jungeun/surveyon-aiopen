namespace SurveyonApi.Infrastructure
{
    public class AuthOptions
    {
        public string AuthCoreBaseUrl { get; set; } = "";
        public string ValidatePath { get; set; } = "login/token/validate";
        public string HeaderName { get; set; } = "X-Auth-Token";
        public string ClientIpHeaderName { get; set; } = "X-Client-IP";
        public int CacheSeconds { get; set; } = 30;
        public bool DisableAuth { get; set; } = false;
        public bool AllowCustomerGroup { get; set; } = false;
        public string? InternalKey { get; set; }
        public string InternalKeyHeaderName { get; set; } = "X-Internal-Key";

        // ── Tier 3 무중단 전환 / 롤백 스위치 ──
        /// <summary>"Audit"(무토큰 S2S 호출 감사로그 기록 후 허용) | "Disabled"(토큰 검증 필수)</summary>
        public string InternalKeyBypassMode { get; set; } = "Audit";

        /// <summary>"Audit"(권한 미보유 프로젝트 접근 감사로그 기록 후 허용) | "Enforce"(403 차단) | "Off"</summary>
        public string ProjectPermissionMode { get; set; } = "Audit";

        /// <summary>타 프로젝트 보기 코드북 불러오기(import/projects, import/codes) 사내 직원 공유 허용 여부</summary>
        public bool AllowCrossProjectCodebookImport { get; set; } = true;

        /// <summary>레거시 자체 로그인(/Login/*) 활성화 여부 (null이면 Development에서만 허용, Production 기본 차단)</summary>
        public bool? EnableLegacyLocalLoginEndpoints { get; set; } = null;

        /// <summary>일반 REST API에서 URL 쿼리(?token=) 토큰 허용 여부 (true일 때 감사 로그 기록)</summary>
        public bool AllowQueryToken { get; set; } = true;

        /// <summary>true 시 GroupCode == "12345678" 단일 기준으로만 마스터 판별</summary>
        public bool StrictGroupCodeMasterOnly { get; set; } = false;

        /// <summary>X-Forwarded-For / X-Real-IP 헤더를 신뢰할 리버스 프록시 IP 접두사 목록</summary>
        public string[] TrustedProxyPrefixes { get; set; } = new[]
        {
            "127.",
            "::1",
            "10.",
            "172.16.",
            "172.17.",
            "172.18.",
            "172.19.",
            "172.2",
            "172.30.",
            "172.31.",
            "192.168."
        };
    }

    public class ValidateRequest
    {
        public string? user { get; set; } = "";
    }

    public class AuthValidationResultJson
    {
        public bool Valid { get; set; }
        public string? UserId { get; set; } = "";
        public string? GroupCode { get; set; } = "";
        public string? GroupPosition { get; set; } = "";
        public string? Username { get; set; } = "";
    }

    public class AuthValidationResponse
    {
        public string Success { get; set; } = "";
        public string Message { get; set; } = "";
        public AuthValidationResultJson? Resultjson { get; set; }
    }
}
