using SurveyonApi.Infrastructure;
using SurveyonApi.Services;
using SurveyonApi.Filters;
using SurveyonApi.Repositories;
using SurveyonApi.Hubs;
using Microsoft.Extensions.DependencyInjection;

// Aspose.Cells 및 엑셀 1252 인코딩 지원 등록
System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

var builder = WebApplication.CreateBuilder(args);

// 기본 요청 본문 크기 제한 (기본 20MB, 대용량 엑셀 업로드 액션은 개별 [RequestSizeLimit(104_857_600)] 적용)
long defaultMaxBodyBytes = builder.Configuration.GetValue<long?>("RequestLimits:DefaultMaxBodyBytes") ?? (20L * 1024 * 1024);
long uploadMaxBodyBytes = builder.Configuration.GetValue<long?>("RequestLimits:UploadMaxBodyBytes") ?? (100L * 1024 * 1024);

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false; // Kestrel Server 헤더 노출 차단
    options.Limits.MaxRequestBodySize = defaultMaxBodyBytes;
});

builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = uploadMaxBodyBytes;
    options.ValueLengthLimit = (int)Math.Min(int.MaxValue, uploadMaxBodyBytes);
});

builder.Services.Configure<IISServerOptions>(options =>
{
    options.MaxRequestBodySize = defaultMaxBodyBytes;
});

// 컨테이너에 서비스 추가.
builder.Services.AddControllers(options =>
{
    options.Filters.Add<AuthCheckFilter>(); // 모든 컨트롤러에 인증 필터 적용
})
.AddNewtonsoftJson();


// ── AuthCore 원격 토큰 검증 및 IMemoryCache 등록 ──
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection("Auth"));
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<IRemoteAuthValidator, RemoteAuthValidator>();
builder.Services.AddHttpClient("AuthCore", (sp, client) =>
{
    var authOpts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthOptions>>().Value;
    var baseUrl = !string.IsNullOrWhiteSpace(authOpts.AuthCoreBaseUrl)
        ? authOpts.AuthCoreBaseUrl
        : "https://stest.hrc.kr/APIs/p/";
    if (!baseUrl.EndsWith("/")) baseUrl += "/";
    client.BaseAddress = new Uri(baseUrl);
    client.Timeout = TimeSpan.FromSeconds(15);
});

builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromMinutes(30);
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo { Title = "SurveyonApi", Version = "v1" });

    // Swagger에서 X-Auth-Token 헤더 입력 지원
    c.AddSecurityDefinition("X-Auth-Token", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Description = "인증 토큰을 입력하세요",
        Name = "X-Auth-Token",
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.ApiKey
    });

    c.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        {
            new Microsoft.OpenApi.Models.OpenApiSecurityScheme
            {
                Reference = new Microsoft.OpenApi.Models.OpenApiReference
                {
                    Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                    Id = "X-Auth-Token"
                }
            },
            new string[] { }
        }
    });

    // Swagger에서 Authorization 헤더 입력 지원 (Bearer 등)
    c.AddSecurityDefinition("Authorization", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
    {
        In = Microsoft.OpenApi.Models.ParameterLocation.Header,
        Description = "Authorization 헤더를 입력하세요 (예: Bearer <token>)",
        Name = "Authorization",
        Type = Microsoft.OpenApi.Models.SecuritySchemeType.ApiKey
    });

    c.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
    {
        {
            new Microsoft.OpenApi.Models.OpenApiSecurityScheme
            {
                Reference = new Microsoft.OpenApi.Models.OpenApiReference
                {
                    Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                    Id = "Authorization"
                }
            },
            new string[] { }
        }
    });

    // X-Internal-Key 헤더 입력란 필터 (시크릿 기본값 미노출)
    c.OperationFilter<InternalKeyHeaderFilter>();
});

// ── CORS 정책: 운영(!IsDevelopment)에서는 허가된 설문온 도메인만 허용 (appsettings Cors:EnforceAllowedOrigins 스위치로 즉시 원복 가능) ──
var configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
var allowedOrigins = (configuredOrigins != null && configuredOrigins.Length > 0)
    ? configuredOrigins
    : new[]
    {
        "https://s.hrc.kr",
        "https://stest.hrc.kr",
        "https://son.hrc.kr",
        "http://localhost:3000",
        "http://localhost:5173",
        "http://localhost:5180",
        "http://127.0.0.1:5180"
    };
bool enforceCorsOrigins = builder.Configuration.GetValue<bool?>("Cors:EnforceAllowedOrigins")
    ?? !builder.Environment.IsDevelopment();

builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
{
    if (enforceCorsOrigins)
    {
        var originSet = new HashSet<string>(
            allowedOrigins.Select(x => x.Trim().TrimEnd('/')),
            StringComparer.OrdinalIgnoreCase);
        p.SetIsOriginAllowed(origin =>
            !string.IsNullOrWhiteSpace(origin) &&
            originSet.Contains(origin.Trim().TrimEnd('/')));
    }
    else
    {
        p.SetIsOriginAllowed(_ => true);
    }

    p.AllowAnyHeader()
     .AllowAnyMethod()
     .AllowCredentials()
     .WithExposedHeaders("Content-Disposition");
}));

// SignalR 실시간 통신 서비스 등록
builder.Services.AddSignalR();

builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IPostgreLib, PostgreLib>();
builder.Services.AddScoped<IMsSqlLib, MsSqlLib>();
// Repository 등록
builder.Services.AddScoped<IMainRepository, MainRepository>();
builder.Services.AddScoped<INewOldJsonService, NewOldJsonService>();
builder.Services.AddScoped<JsonHong>();

// AI오픈분석 › 분석 페이지 (/analysis/*)
builder.Services.AddScoped<IAnalysisRepository, AnalysisRepository>();
builder.Services.AddScoped<IAnalysisService, AnalysisService>();
builder.Services.AddSingleton<IWorkerService, WorkerService>();
builder.Services.AddSingleton<IQueueSendingService, QueueSendingService>();

// 프로젝트 동기화 프로그래스 진행 상태 관리 서비스 등록 (Singleton)
builder.Services.AddSingleton<IProjectProgressService, ProjectProgressService>();

builder.Services.AddHttpClient(); // 외부 API 호출용

var app = builder.Build();

// 기본 보안 응답 헤더 적용 (X-Content-Type-Options, X-Frame-Options, Referrer-Policy)
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers.TryAdd("X-Content-Type-Options", "nosniff");
        headers.TryAdd("X-Frame-Options", "SAMEORIGIN");
        headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
        headers.Remove("X-Powered-By");
        headers.Remove("Server");
        return Task.CompletedTask;
    });
    await next();
});

// HTTP 요청 파이프라인 구성.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
else
{
    app.UseExceptionHandler("/error");
}
app.UseHttpsRedirection();
app.UseCors();
app.UseAuthorization();
app.UseSession();

app.MapControllers();
app.MapHub<WorkerHub>("/hubs/worker");

app.Run();
