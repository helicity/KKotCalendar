using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KKotCalendarWidget.Models;
using Google;
using Google.Apis.Auth;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Calendar.v3;
using Google.Apis.Calendar.v3.Data;
using Google.Apis.Services;
using Google.Apis.Util.Store;

namespace KKotCalendarWidget.Services;

public interface IGoogleCalendarClientAdapter
{
    string? SignedInEmail { get; }

    Task<bool> HasStoredCredentialAsync(WidgetSettings settings, CancellationToken cancellationToken);
    Task<bool> AuthorizeInteractiveAsync(WidgetSettings settings, CancellationToken cancellationToken);
    Task ClearStoredCredentialAsync(WidgetSettings settings, CancellationToken cancellationToken);

    Task<(string? RemoteId, string? ETag, DateTime? UpdatedUtc)> InsertEventAsync(
        string calendarId,
        CalendarEventItem item,
        CancellationToken cancellationToken);

    Task<(string? ETag, DateTime? UpdatedUtc)> UpdateEventAsync(
        string calendarId,
        CalendarEventItem item,
        CancellationToken cancellationToken);

    Task DeleteEventAsync(
        string calendarId,
        string remoteEventId,
        CancellationToken cancellationToken);

    Task<RemoteFetchBatch> FetchChangesAsync(
        string calendarId,
        string? syncToken,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        CancellationToken cancellationToken);
}

public sealed record RemoteFetchBatch(
    IReadOnlyList<CalendarEventItem> Upserts,
    IReadOnlyList<string> DeletedRemoteIds,
    string? NextSyncToken,
    bool WasFullReset);

/// <summary>
/// Loopback OAuth 2.0 code receiver with cryptographic CSRF state generation and constant-time verification.
/// </summary>
public sealed class CsrfProtectedLoopbackCodeReceiver : ICodeReceiver
{
    private const string SuccessHtml =
        "<html><head><meta charset='utf-8'><title>인증 완료</title></head>" +
        "<body style='font-family:Segoe UI,sans-serif;text-align:center;padding:48px;background:#0f172a;color:#f8fafc;'>" +
        "<h2>Google 로그인 인증이 완료되었습니다.</h2>" +
        "<p>이 브라우저 창을 닫고 데스크톱 캘린더 위젯으로 돌아가세요.</p>" +
        "<script>setTimeout(function(){window.close();}, 1200);</script>" +
        "</body></html>";

    private readonly ICodeReceiver _inner;

    public string RedirectUri => _inner.RedirectUri;

    public CsrfProtectedLoopbackCodeReceiver(ICodeReceiver? inner = null)
    {
        _inner = inner ?? new LocalServerCodeReceiver(
            SuccessHtml,
            LocalServerCodeReceiver.CallbackUriChooserStrategy.Default);
    }

    public async Task<AuthorizationCodeResponseUrl> ReceiveCodeAsync(
        AuthorizationCodeRequestUrl url,
        CancellationToken taskCancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);

        var expectedState = CreateCryptoToken(32);
        url.State = expectedState;

        var response = await _inner.ReceiveCodeAsync(url, taskCancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            throw new SecurityException("OAuth 콜백 응답을 받지 못했습니다.");
        }

        if (!ConstantTimeEquals(expectedState, response.State))
        {
            throw new SecurityException("OAuth state 불일치: CSRF 검증에 실패했습니다.");
        }

        if (!string.IsNullOrWhiteSpace(response.Error))
        {
            throw new InvalidOperationException($"Google OAuth 인증 거부/오류: {response.Error} {response.ErrorDescription}".Trim());
        }

        return response;
    }

    internal static string CreateCryptoToken(int byteLength)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteLength);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    internal static bool ConstantTimeEquals(string expected, string? actual)
    {
        if (string.IsNullOrEmpty(actual))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }
}

public sealed class GoogleCalendarClientAdapter : IGoogleCalendarClientAdapter
{
    private static readonly string[] Scopes =
    [
        "openid",
        "email",
        "profile",
        CalendarService.Scope.Calendar
    ];

    private const string ApplicationName = "KKotCalendarWidget";
    private const string UserKey = "user";

    private readonly string _tokenDirectory;
    private CalendarService? _calendarService;
    private UserCredential? _credential;
    private PkceGoogleAuthorizationCodeFlow? _activeFlow;

    public string? SignedInEmail { get; private set; }

    public GoogleCalendarClientAdapter(string? tokenDirectory = null)
    {
        _tokenDirectory = string.IsNullOrWhiteSpace(tokenDirectory)
            ? AppPaths.TokenDirectoryPath
            : tokenDirectory;
    }

    public async Task<bool> HasStoredCredentialAsync(WidgetSettings settings, CancellationToken cancellationToken)
    {
        var secrets = await TryLoadClientSecretsAsync(settings, cancellationToken).ConfigureAwait(false);
        if (secrets is null)
        {
            return false;
        }

        Directory.CreateDirectory(_tokenDirectory);
        var dataStore = new FileDataStore(_tokenDirectory, fullPath: true);

        var flow = CreatePkceFlow(secrets, dataStore, nonce: null, prompt: null);
        var token = await flow.LoadTokenAsync(UserKey, cancellationToken).ConfigureAwait(false);
        if (token is null || string.IsNullOrWhiteSpace(token.RefreshToken))
        {
            flow.Dispose();
            return false;
        }

        _activeFlow?.Dispose();
        _activeFlow = flow;
        _credential = new UserCredential(flow, UserKey, token);
        _calendarService = CreateService(_credential);
        SignedInEmail = await TryExtractEmailFromIdTokenAsync(token.IdToken, secrets.ClientId, expectedNonce: null)
            .ConfigureAwait(false);
        return true;
    }

    public async Task<bool> AuthorizeInteractiveAsync(WidgetSettings settings, CancellationToken cancellationToken)
    {
        var secrets = await TryLoadClientSecretsAsync(settings, cancellationToken).ConfigureAwait(false);
        if (secrets is null)
        {
            throw new InvalidOperationException(
                "Google OAuth 클라이언트 자격 증명(credentials.json 또는 Client ID/Secret)이 설정되지 않았습니다.");
        }

        Directory.CreateDirectory(_tokenDirectory);
        var dataStore = new FileDataStore(_tokenDirectory, fullPath: true);

        // Clear any previous local token so interactive OIDC login runs cleanly with fresh PKCE + state + nonce.
        await ClearLocalDataStoreAsync(dataStore, cancellationToken).ConfigureAwait(false);

        var nonce = CsrfProtectedLoopbackCodeReceiver.CreateCryptoToken(32);
        var flow = CreatePkceFlow(secrets, dataStore, nonce, prompt: "select_account");
        var codeReceiver = new CsrfProtectedLoopbackCodeReceiver();
        var installedApp = new AuthorizationCodeInstalledApp(flow, codeReceiver);

        try
        {
            var credential = await installedApp.AuthorizeAsync(UserKey, cancellationToken).ConfigureAwait(false);
            if (credential is null)
            {
                flow.Dispose();
                return false;
            }

            if (string.IsNullOrWhiteSpace(credential.Token?.IdToken))
            {
                await SafeRevokeAndDeleteAsync(flow, credential.Token, cancellationToken).ConfigureAwait(false);
                flow.Dispose();
                throw new SecurityException("OIDC ID Token이 응답에 포함되지 않았습니다.");
            }

            var payload = await GoogleJsonWebSignature.ValidateAsync(
                credential.Token.IdToken,
                new GoogleJsonWebSignature.ValidationSettings
                {
                    Audience = [secrets.ClientId]
                }).ConfigureAwait(false);

            if (!CsrfProtectedLoopbackCodeReceiver.ConstantTimeEquals(nonce, payload.Nonce))
            {
                await SafeRevokeAndDeleteAsync(flow, credential.Token, cancellationToken).ConfigureAwait(false);
                flow.Dispose();
                throw new SecurityException("OIDC ID Token nonce 검증에 실패했습니다.");
            }

            _activeFlow?.Dispose();
            _activeFlow = flow;
            _credential = credential;
            _calendarService = CreateService(credential);
            SignedInEmail = payload.Email;
            return true;
        }
        catch
        {
            flow.Dispose();
            throw;
        }
    }

    public async Task ClearStoredCredentialAsync(WidgetSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            if (_credential is not null)
            {
                try
                {
                    await _credential.RevokeTokenAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // Even if offline or token already expired, always proceed to clear local tokens.
                }
            }
            else
            {
                var secrets = await TryLoadClientSecretsAsync(settings, cancellationToken).ConfigureAwait(false);
                if (secrets is not null && Directory.Exists(_tokenDirectory))
                {
                    var dataStore = new FileDataStore(_tokenDirectory, fullPath: true);
                    using var flow = CreatePkceFlow(secrets, dataStore, nonce: null, prompt: null);
                    var token = await flow.LoadTokenAsync(UserKey, cancellationToken).ConfigureAwait(false);
                    if (token is not null)
                    {
                        await SafeRevokeAndDeleteAsync(flow, token, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            _calendarService?.Dispose();
            _calendarService = null;
            _credential = null;
            _activeFlow?.Dispose();
            _activeFlow = null;
            SignedInEmail = null;

            if (Directory.Exists(_tokenDirectory))
            {
                foreach (var file in Directory.GetFiles(_tokenDirectory))
                {
                    File.Delete(file);
                }
            }
        }
    }

    public async Task<(string? RemoteId, string? ETag, DateTime? UpdatedUtc)> InsertEventAsync(
        string calendarId,
        CalendarEventItem item,
        CancellationToken cancellationToken)
    {
        var service = EnsureService();
        var googleEvent = ToGoogleEvent(item);
        var created = await service.Events.Insert(googleEvent, calendarId)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);

        return (created.Id, created.ETag, created.UpdatedDateTimeOffset?.UtcDateTime ?? DateTime.UtcNow);
    }

    public async Task<(string? ETag, DateTime? UpdatedUtc)> UpdateEventAsync(
        string calendarId,
        CalendarEventItem item,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.RemoteId))
        {
            throw new InvalidOperationException("RemoteId is required to update a Google Calendar event.");
        }

        var service = EnsureService();
        var googleEvent = ToGoogleEvent(item);
        var updated = await service.Events.Update(googleEvent, calendarId, item.RemoteId)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);

        return (updated.ETag, updated.UpdatedDateTimeOffset?.UtcDateTime ?? DateTime.UtcNow);
    }

    public async Task DeleteEventAsync(
        string calendarId,
        string remoteEventId,
        CancellationToken cancellationToken)
    {
        var service = EnsureService();
        try
        {
            await service.Events.Delete(calendarId, remoteEventId)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            // Already deleted remotely; treat as success.
        }
    }

    public async Task<RemoteFetchBatch> FetchChangesAsync(
        string calendarId,
        string? syncToken,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        CancellationToken cancellationToken)
    {
        var service = EnsureService();

        try
        {
            return await ExecuteFetchAsync(service, calendarId, syncToken, windowStart, windowEnd, wasReset: false, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.Gone && !string.IsNullOrWhiteSpace(syncToken))
        {
            return await ExecuteFetchAsync(service, calendarId, syncToken: null, windowStart, windowEnd, wasReset: true, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static PkceGoogleAuthorizationCodeFlow CreatePkceFlow(
        ClientSecrets secrets,
        IDataStore dataStore,
        string? nonce,
        string? prompt)
    {
        return new PkceGoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = secrets,
            Scopes = Scopes,
            DataStore = dataStore,
            Nonce = nonce,
            Prompt = prompt
        });
    }

    private static async Task SafeRevokeAndDeleteAsync(
        GoogleAuthorizationCodeFlow flow,
        TokenResponse? token,
        CancellationToken cancellationToken)
    {
        var tokenToRevoke = token?.RefreshToken ?? token?.AccessToken;
        if (!string.IsNullOrWhiteSpace(tokenToRevoke))
        {
            try
            {
                await flow.RevokeTokenAsync(UserKey, tokenToRevoke, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore network failure during revocation so local cleanup always succeeds.
            }
        }

        await flow.DeleteTokenAsync(UserKey, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ClearLocalDataStoreAsync(IDataStore dataStore, CancellationToken cancellationToken)
    {
        await dataStore.DeleteAsync<TokenResponse>(UserKey).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task<string?> TryExtractEmailFromIdTokenAsync(
        string? idToken,
        string clientId,
        string? expectedNonce)
    {
        if (string.IsNullOrWhiteSpace(idToken))
        {
            return null;
        }

        try
        {
            var payload = await GoogleJsonWebSignature.ValidateAsync(
                idToken,
                new GoogleJsonWebSignature.ValidationSettings
                {
                    Audience = [clientId],
                    ExpirationTimeClockTolerance = TimeSpan.FromDays(3650)
                }).ConfigureAwait(false);

            if (expectedNonce is not null && !CsrfProtectedLoopbackCodeReceiver.ConstantTimeEquals(expectedNonce, payload.Nonce))
            {
                return null;
            }

            return payload.Email;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<RemoteFetchBatch> ExecuteFetchAsync(
        CalendarService service,
        string calendarId,
        string? syncToken,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        bool wasReset,
        CancellationToken cancellationToken)
    {
        var upserts = new List<CalendarEventItem>();
        var deletedIds = new List<string>();
        string? pageToken = null;
        string? nextSyncToken = null;

        do
        {
            var request = service.Events.List(calendarId);
            request.MaxResults = 250;
            request.PageToken = pageToken;
            request.SingleEvents = false;

            if (!string.IsNullOrWhiteSpace(syncToken))
            {
                request.SyncToken = syncToken;
                request.ShowDeleted = true;
            }
            else
            {
                request.TimeMinDateTimeOffset = windowStart;
                request.TimeMaxDateTimeOffset = windowEnd;
                request.ShowDeleted = false;
            }

            var response = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            if (response.Items is not null)
            {
                foreach (var ev in response.Items)
                {
                    if (string.Equals(ev.Status, "cancelled", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(ev.Id))
                        {
                            deletedIds.Add(ev.Id);
                        }
                        continue;
                    }

                    var mapped = FromGoogleEvent(calendarId, ev);
                    if (mapped is not null)
                    {
                        upserts.Add(mapped);
                    }
                }
            }

            pageToken = response.NextPageToken;
            if (!string.IsNullOrWhiteSpace(response.NextSyncToken))
            {
                nextSyncToken = response.NextSyncToken;
            }
        }
        while (!string.IsNullOrWhiteSpace(pageToken));

        return new RemoteFetchBatch(upserts, deletedIds, nextSyncToken, wasReset);
    }

    private CalendarService EnsureService()
    {
        return _calendarService ?? throw new InvalidOperationException("Google Calendar 서비스가 인증되지 않았습니다.");
    }

    private static CalendarService CreateService(UserCredential credential)
    {
        return new CalendarService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = ApplicationName
        });
    }

    private static async Task<ClientSecrets?> TryLoadClientSecretsAsync(
        WidgetSettings settings,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(settings.GoogleClientId) &&
            !string.IsNullOrWhiteSpace(settings.GoogleClientSecret))
        {
            return new ClientSecrets
            {
                ClientId = settings.GoogleClientId.Trim(),
                ClientSecret = settings.GoogleClientSecret.Trim()
            };
        }

        var candidatePath = !string.IsNullOrWhiteSpace(settings.GoogleClientSecretsPath)
            ? settings.GoogleClientSecretsPath
            : AppPaths.DefaultCredentialsFilePath;

        if (!File.Exists(candidatePath))
        {
            var localFallback = Path.Combine(AppContext.BaseDirectory, "credentials.json");
            if (!File.Exists(localFallback))
            {
                return null;
            }
            candidatePath = localFallback;
        }

        await using var stream = File.OpenRead(candidatePath);
        var loaded = await GoogleClientSecrets.FromStreamAsync(stream, cancellationToken).ConfigureAwait(false);
        return loaded.Secrets;
    }

    private static Event ToGoogleEvent(CalendarEventItem item)
    {
        var ev = new Event
        {
            Summary = item.Summary,
            Description = string.IsNullOrWhiteSpace(item.Description) ? null : item.Description
        };

        if (item.IsAllDay)
        {
            var startDate = item.StartLocal.Date;
            var exclusiveEnd = item.EndLocal.Date > startDate
                ? item.EndLocal.Date
                : startDate.AddDays(1);

            ev.Start = new EventDateTime { Date = startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            ev.End = new EventDateTime { Date = exclusiveEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        }
        else
        {
            var startOffset = new DateTimeOffset(DateTime.SpecifyKind(item.StartLocal, DateTimeKind.Local));
            var endLocal = item.EndLocal > item.StartLocal ? item.EndLocal : item.StartLocal.AddHours(1);
            var endOffset = new DateTimeOffset(DateTime.SpecifyKind(endLocal, DateTimeKind.Local));

            ev.Start = new EventDateTime
            {
                DateTimeDateTimeOffset = startOffset,
                TimeZone = TimeZoneInfo.Local.Id
            };
            ev.End = new EventDateTime
            {
                DateTimeDateTimeOffset = endOffset,
                TimeZone = TimeZoneInfo.Local.Id
            };
        }

        return ev;
    }

    private static CalendarEventItem? FromGoogleEvent(string calendarId, Event ev)
    {
        if (ev.Start is null)
        {
            return null;
        }

        bool isAllDay = !string.IsNullOrWhiteSpace(ev.Start.Date);
        DateTime startLocal;
        DateTime endLocal;

        if (isAllDay)
        {
            if (!DateTime.TryParseExact(ev.Start.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out startLocal))
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(ev.End?.Date) ||
                !DateTime.TryParseExact(ev.End.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out endLocal))
            {
                endLocal = startLocal.AddDays(1);
            }
        }
        else
        {
            if (ev.Start.DateTimeDateTimeOffset is null)
            {
                return null;
            }

            startLocal = ev.Start.DateTimeDateTimeOffset.Value.LocalDateTime;
            endLocal = ev.End?.DateTimeDateTimeOffset?.LocalDateTime ?? startLocal.AddHours(1);
        }

        return new CalendarEventItem
        {
            RemoteId = ev.Id,
            ETag = ev.ETag,
            CalendarId = calendarId,
            Summary = string.IsNullOrWhiteSpace(ev.Summary) ? "(제목 없음)" : ev.Summary,
            Description = ev.Description,
            StartLocal = startLocal,
            EndLocal = endLocal,
            IsAllDay = isAllDay,
            RemoteUpdatedUtc = ev.UpdatedDateTimeOffset?.UtcDateTime ?? DateTime.UtcNow,
            LocalUpdatedUtc = ev.UpdatedDateTimeOffset?.UtcDateTime ?? DateTime.UtcNow,
            SyncState = EventSyncState.Synced
        };
    }
}

public sealed class GoogleCalendarSyncService : ICalendarSyncService
{
    private readonly ILocalCacheStore _cacheStore;
    private readonly ISettingsService _settingsService;
    private readonly IGoogleCalendarClientAdapter _client;
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    private bool _isAuthenticated;
    private SyncStatusSnapshot _currentStatus = new(
        SyncStateKind.AuthRequired,
        false,
        "Google 연결 필요",
        null,
        0,
        null);

    public SyncStatusSnapshot CurrentStatus => _currentStatus;
    public event EventHandler<SyncStatusSnapshot>? StatusChanged;

    public GoogleCalendarSyncService(
        ILocalCacheStore cacheStore,
        ISettingsService settingsService,
        IGoogleCalendarClientAdapter? client = null)
    {
        _cacheStore = cacheStore;
        _settingsService = settingsService;
        _client = client ?? new GoogleCalendarClientAdapter();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await _cacheStore.LoadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var pendingCount = snapshot.PendingQueue.Count;

        try
        {
            _isAuthenticated = await _client.HasStoredCredentialAsync(_settingsService.Current, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _isAuthenticated = false;
            UpdateStatus(new SyncStatusSnapshot(
                SyncStateKind.AuthRequired,
                false,
                "인증 확인 실패",
                snapshot.LastSyncUtc,
                pendingCount,
                ex.Message));
            return;
        }

        if (_isAuthenticated)
        {
            var accountLabel = string.IsNullOrWhiteSpace(_client.SignedInEmail)
                ? "Google 연결됨"
                : _client.SignedInEmail;
            UpdateStatus(new SyncStatusSnapshot(
                SyncStateKind.Idle,
                true,
                snapshot.LastSyncUtc is not null
                    ? $"{accountLabel} · 마지막 동기화 {snapshot.LastSyncUtc.Value.ToLocalTime():HH:mm}"
                    : $"{accountLabel} (OIDC)",
                snapshot.LastSyncUtc,
                pendingCount,
                null,
                _client.SignedInEmail));
        }
        else
        {
            UpdateStatus(new SyncStatusSnapshot(
                SyncStateKind.AuthRequired,
                false,
                pendingCount > 0 ? $"오프라인 ({pendingCount}건 대기)" : "Google 연결 필요",
                snapshot.LastSyncUtc,
                pendingCount,
                null));
        }
    }

    public async Task<bool> ConnectAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            UpdateStatus(_currentStatus with
            {
                State = SyncStateKind.Syncing,
                StatusText = "브라우저에서 OIDC 로그인 진행 중...",
                LastError = null
            });

            _isAuthenticated = await _client.AuthorizeInteractiveAsync(_settingsService.Current, cancellationToken)
                .ConfigureAwait(false);

            if (_isAuthenticated)
            {
                await SyncNowAsync(cancellationToken).ConfigureAwait(false);
            }

            return _isAuthenticated;
        }
        catch (Exception ex)
        {
            var queue = await _cacheStore.GetPendingQueueAsync(cancellationToken).ConfigureAwait(false);
            _isAuthenticated = false;
            UpdateStatus(new SyncStatusSnapshot(
                SyncStateKind.Error,
                false,
                "Google OIDC 인증 실패",
                _currentStatus.LastSyncUtc,
                queue.Count,
                ex.Message));
            return false;
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await _client.ClearStoredCredentialAsync(_settingsService.Current, cancellationToken).ConfigureAwait(false);
        await _cacheStore.ResetSyncStateAsync(cancellationToken).ConfigureAwait(false);
        _isAuthenticated = false;

        var queue = await _cacheStore.GetPendingQueueAsync(cancellationToken).ConfigureAwait(false);
        UpdateStatus(new SyncStatusSnapshot(
            SyncStateKind.AuthRequired,
            false,
            "Google 인증 해제됨",
            null,
            queue.Count,
            null,
            null));
    }

    public async Task<SyncExecutionResult> SyncNowAsync(CancellationToken cancellationToken = default)
    {
        if (!await _syncGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new SyncExecutionResult(false, 0, 0, 0, 0, "동기화가 이미 진행 중입니다.");
        }

        try
        {
            var queueBefore = await _cacheStore.GetPendingQueueAsync(cancellationToken).ConfigureAwait(false);
            if (!_isAuthenticated)
            {
                _isAuthenticated = await _client.HasStoredCredentialAsync(_settingsService.Current, cancellationToken)
                    .ConfigureAwait(false);

                if (!_isAuthenticated)
                {
                    UpdateStatus(new SyncStatusSnapshot(
                        SyncStateKind.AuthRequired,
                        false,
                        queueBefore.Count > 0 ? $"오프라인 ({queueBefore.Count}건 대기)" : "Google 연결 필요",
                        _currentStatus.LastSyncUtc,
                        queueBefore.Count,
                        null));
                    return new SyncExecutionResult(false, 0, 0, 0, 0, "Google 계정 인증이 필요합니다.");
                }
            }

            UpdateStatus(_currentStatus with
            {
                State = SyncStateKind.Syncing,
                StatusText = "동기화 중...",
                LastError = null,
                SignedInEmail = _client.SignedInEmail
            });

            var calendarId = string.IsNullOrWhiteSpace(_settingsService.Current.SelectedCalendarId)
                ? "primary"
                : _settingsService.Current.SelectedCalendarId;

            int pushedCount = 0;
            var pushErrors = new List<string>();

            foreach (var q in queueBefore)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var evt = await _cacheStore.GetEventByLocalIdAsync(q.LocalEventId, cancellationToken).ConfigureAwait(false);

                try
                {
                    switch (q.Operation)
                    {
                        case SyncOperationType.Create:
                            if (evt is null || evt.IsDeleted)
                            {
                                await _cacheStore.MarkQueueItemSucceededAsync(q.QueueId, null, null, DateTime.UtcNow, cancellationToken)
                                    .ConfigureAwait(false);
                                break;
                            }

                            var created = await _client.InsertEventAsync(calendarId, evt, cancellationToken).ConfigureAwait(false);
                            await _cacheStore.MarkQueueItemSucceededAsync(
                                q.QueueId,
                                created.RemoteId,
                                created.ETag,
                                created.UpdatedUtc,
                                cancellationToken).ConfigureAwait(false);
                            pushedCount++;
                            break;

                        case SyncOperationType.Update:
                            if (evt is null || evt.IsDeleted)
                            {
                                await _cacheStore.MarkQueueItemSucceededAsync(q.QueueId, null, null, DateTime.UtcNow, cancellationToken)
                                    .ConfigureAwait(false);
                                break;
                            }

                            if (string.IsNullOrWhiteSpace(evt.RemoteId))
                            {
                                var inserted = await _client.InsertEventAsync(calendarId, evt, cancellationToken).ConfigureAwait(false);
                                await _cacheStore.MarkQueueItemSucceededAsync(
                                    q.QueueId,
                                    inserted.RemoteId,
                                    inserted.ETag,
                                    inserted.UpdatedUtc,
                                    cancellationToken).ConfigureAwait(false);
                            }
                            else
                            {
                                var updated = await _client.UpdateEventAsync(calendarId, evt, cancellationToken).ConfigureAwait(false);
                                await _cacheStore.MarkQueueItemSucceededAsync(
                                    q.QueueId,
                                    evt.RemoteId,
                                    updated.ETag,
                                    updated.UpdatedUtc,
                                    cancellationToken).ConfigureAwait(false);
                            }
                            pushedCount++;
                            break;

                        case SyncOperationType.Delete:
                            var remoteIdToDelete = q.RemoteEventId ?? evt?.RemoteId;
                            if (!string.IsNullOrWhiteSpace(remoteIdToDelete))
                            {
                                await _client.DeleteEventAsync(calendarId, remoteIdToDelete, cancellationToken)
                                    .ConfigureAwait(false);
                            }

                            await _cacheStore.MarkQueueItemSucceededAsync(
                                q.QueueId,
                                remoteIdToDelete,
                                null,
                                DateTime.UtcNow,
                                cancellationToken).ConfigureAwait(false);
                            pushedCount++;
                            break;
                    }
                }
                catch (Exception ex) when (ex is GoogleApiException or HttpRequestException or TaskCanceledException)
                {
                    await _cacheStore.MarkQueueItemFailedAsync(q.QueueId, ex.Message, cancellationToken).ConfigureAwait(false);
                    pushErrors.Add(ex.Message);
                }
            }

            var snap = await _cacheStore.LoadSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var windowStart = DateTimeOffset.Now.AddMonths(-6);
            var windowEnd = DateTimeOffset.Now.AddMonths(12);

            var batch = await _client.FetchChangesAsync(
                calendarId,
                snap.SyncToken,
                windowStart,
                windowEnd,
                cancellationToken).ConfigureAwait(false);

            var nowUtc = DateTime.UtcNow;
            var statusSummary = pushErrors.Count > 0
                ? $"일부 전송 오류 ({pushErrors.Count}건)"
                : $"동기화 완료 ({nowUtc.ToLocalTime():HH:mm})";

            var merge = await _cacheStore.ApplyRemoteChangesAsync(
                batch.Upserts,
                batch.DeletedRemoteIds,
                batch.NextSyncToken,
                nowUtc,
                statusSummary,
                cancellationToken).ConfigureAwait(false);

            var remainingQueue = await _cacheStore.GetPendingQueueAsync(cancellationToken).ConfigureAwait(false);
            var message = BuildSummaryMessage(pushedCount, merge, pushErrors);

            UpdateStatus(new SyncStatusSnapshot(
                pushErrors.Count > 0 ? SyncStateKind.Error : SyncStateKind.Synced,
                true,
                message,
                nowUtc,
                remainingQueue.Count,
                pushErrors.Count > 0 ? pushErrors[0] : null,
                _client.SignedInEmail));

            return new SyncExecutionResult(
                pushErrors.Count == 0,
                pushedCount,
                merge.AppliedCount,
                merge.DeletedCount,
                merge.ConflictCount,
                message);
        }
        catch (Exception ex)
        {
            var queueAfter = await _cacheStore.GetPendingQueueAsync(cancellationToken).ConfigureAwait(false);
            var errorText = ex is HttpRequestException
                ? "네트워크 오류 — 오프라인 대기 중"
                : $"동기화 오류: {ex.Message}";

            UpdateStatus(new SyncStatusSnapshot(
                SyncStateKind.Error,
                _isAuthenticated,
                queueAfter.Count > 0 ? $"{errorText} ({queueAfter.Count}건 대기)" : errorText,
                _currentStatus.LastSyncUtc,
                queueAfter.Count,
                ex.Message,
                _client.SignedInEmail));

            return new SyncExecutionResult(false, 0, 0, 0, 0, ex.Message);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private static string BuildSummaryMessage(
        int pushedCount,
        RemoteMergeResult merge,
        IReadOnlyCollection<string> pushErrors)
    {
        if (pushErrors.Count > 0)
        {
            return $"동기화 일부 실패 (대기 {pushErrors.Count}건)";
        }

        var timeLabel = DateTime.Now.ToString("HH:mm");
        if (merge.ConflictCount > 0)
        {
            return $"동기화 완료 ({timeLabel} · 충돌 {merge.ConflictCount}건 최신 기준 병합)";
        }

        if (pushedCount > 0 || merge.AppliedCount > 0 || merge.DeletedCount > 0)
        {
            return $"동기화 완료 ({timeLabel} · ↑{pushedCount} ↓{merge.AppliedCount + merge.DeletedCount})";
        }

        return $"최신 상태 ({timeLabel})";
    }

    private void UpdateStatus(SyncStatusSnapshot snapshot)
    {
        _currentStatus = snapshot;
        StatusChanged?.Invoke(this, snapshot);
    }
}
