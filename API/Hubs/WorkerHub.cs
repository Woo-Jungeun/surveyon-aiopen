using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using SurveyonApi.Infrastructure;

namespace SurveyonApi.Hubs
{
    /// <summary>
    /// AI 오픈 분석 worker_0427.exe 실행 로그 및 상태값을 실시간으로 스트리밍하기 위한 SignalR Hub
    /// 레거시 worker_api_web.aspx의 hub.server.join(job) / leave(job)과 완벽 호환
    ///  - 연결 시 RemoteAuthValidator를 통해 통합 로그인 토큰·IP·사내 직원(고객 그룹 99999999 차단) 검증 수행
    /// </summary>
    public class WorkerHub : Hub
    {
        private readonly ILogger<WorkerHub> _logger;
        private readonly IRemoteAuthValidator _authValidator;
        private readonly SurveyonApi.Services.IWorkerService _workerService;
        private readonly SurveyonApi.Repositories.IMainRepository _mainRepository;
        private readonly Microsoft.Extensions.Options.IOptions<AuthOptions> _authOpts;

        public WorkerHub(
            ILogger<WorkerHub> logger,
            IRemoteAuthValidator authValidator,
            SurveyonApi.Services.IWorkerService workerService,
            SurveyonApi.Repositories.IMainRepository mainRepository,
            Microsoft.Extensions.Options.IOptions<AuthOptions> authOpts)
        {
            _logger = logger;
            _authValidator = authValidator;
            _workerService = workerService;
            _mainRepository = mainRepository;
            _authOpts = authOpts;
        }

        public override async Task OnConnectedAsync()
        {
            var httpContext = Context.GetHttpContext();
            if (httpContext != null)
            {
                var outcome = await _authValidator.ValidateAsync(
                    httpContext,
                    userIdFromBody: null,
                    allowSignalRAccessTokenQuery: true,
                    ct: Context.ConnectionAborted);

                if (!outcome.IsAllowed)
                {
                    _logger.LogWarning(
                        "[WorkerHub] Unauthorized SignalR connection aborted. ConnectionId={ConnectionId} Status={Status} Code={Code} Msg={Msg}",
                        Context.ConnectionId, outcome.StatusCode, outcome.ErrorCode, outcome.Message);
                    Context.Abort();
                    throw new HubException($"[{outcome.ErrorCode}] {outcome.Message}");
                }
            }

            await base.OnConnectedAsync();
        }

        public async Task Join(string job)
        {
            if (!string.IsNullOrWhiteSpace(job))
            {
                var httpContext = Context.GetHttpContext();
                var opt = _authOpts.Value;
                string? jobPn = _workerService.GetJobProjectNum(job);
                if (!string.IsNullOrEmpty(jobPn) && httpContext != null && !opt.DisableAuth)
                {
                    bool isMaster = httpContext.Items.TryGetValue("IsMasterAccount", out var m) && m is bool mb && mb;
                    string userId = httpContext.Items["UserId"]?.ToString()?.Trim() ?? "";
                    string mode = (opt.ProjectPermissionMode ?? "Audit").Trim();
                    if (!isMaster && !string.IsNullOrEmpty(userId) && userId != "SYSTEM" && !string.Equals(mode, "Off", StringComparison.OrdinalIgnoreCase))
                    {
                        bool hasPerm = await _mainRepository.HasProjectPermissionAsync(userId, jobPn, allowHrc: true, Context.ConnectionAborted);
                        if (!hasPerm)
                        {
                            if (string.Equals(mode, "Enforce", StringComparison.OrdinalIgnoreCase))
                            {
                                _logger.LogWarning("[WorkerHub] Blocked unauthorized job group join: UserId={UserId} Job={Job} Pn={Pn}", userId, job, jobPn);
                                throw new HubException("[403] 해당 작업에 대한 접근 권한이 없습니다.");
                            }
                            _logger.LogWarning("[WorkerHubAudit] User without explicit pro_permission joined job group (Audit): UserId={UserId} Job={Job} Pn={Pn}", userId, job, jobPn);
                        }
                    }
                }

                await Groups.AddToGroupAsync(Context.ConnectionId, job);
                _logger.LogInformation("[WorkerHub] Client {ConnectionId} joined job group {Job}", Context.ConnectionId, job);
            }
        }

        public async Task Leave(string job)
        {
            if (!string.IsNullOrWhiteSpace(job))
            {
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, job);
                _logger.LogInformation("[WorkerHub] Client {ConnectionId} left job group {Job}", Context.ConnectionId, job);
            }
        }
    }
}
