using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using KKotCalendarWidget.Models;
using KKotCalendarWidget.Services;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Auth.OAuth2.Responses;

namespace KKotCalendarWidget.Tests;

public class GoogleCalendarSyncServiceTests : IDisposable
{
    private readonly string _tempDir;

    public GoogleCalendarSyncServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DCW_Sync_Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class FakeGoogleClientAdapter : IGoogleCalendarClientAdapter
    {
        public bool IsAuthenticated { get; set; } = true;
        public string? SignedInEmail { get; set; } = "user@example.com";
        public bool ThrowOnInsert { get; set; }
        public int ClearCredentialCalls { get; private set; }
        public List<CalendarEventItem> Inserted { get; } = new();
        public List<CalendarEventItem> Updated { get; } = new();
        public List<string> DeletedIds { get; } = new();
        public RemoteFetchBatch NextBatch { get; set; } = new([], [], "tok-1", false);

        public Task<bool> HasStoredCredentialAsync(WidgetSettings settings, CancellationToken cancellationToken)
            => Task.FromResult(IsAuthenticated);

        public Task<bool> AuthorizeInteractiveAsync(WidgetSettings settings, CancellationToken cancellationToken)
        {
            IsAuthenticated = true;
            SignedInEmail = "oidc@example.com";
            return Task.FromResult(true);
        }

        public Task ClearStoredCredentialAsync(WidgetSettings settings, CancellationToken cancellationToken)
        {
            ClearCredentialCalls++;
            IsAuthenticated = false;
            SignedInEmail = null;
            return Task.CompletedTask;
        }

        public Task<(string? RemoteId, string? ETag, DateTime? UpdatedUtc)> InsertEventAsync(
            string calendarId,
            CalendarEventItem item,
            CancellationToken cancellationToken)
        {
            if (ThrowOnInsert)
            {
                throw new HttpRequestException("Simulated network error");
            }

            Inserted.Add(item.Clone());
            return Task.FromResult<(string?, string?, DateTime?)>(("g-100", "etag-1", DateTime.UtcNow));
        }

        public Task<(string? ETag, DateTime? UpdatedUtc)> UpdateEventAsync(
            string calendarId,
            CalendarEventItem item,
            CancellationToken cancellationToken)
        {
            Updated.Add(item.Clone());
            return Task.FromResult<(string?, DateTime?)>(("etag-2", DateTime.UtcNow));
        }

        public Task DeleteEventAsync(string calendarId, string remoteEventId, CancellationToken cancellationToken)
        {
            DeletedIds.Add(remoteEventId);
            return Task.CompletedTask;
        }

        public Task<RemoteFetchBatch> FetchChangesAsync(
            string calendarId,
            string? syncToken,
            DateTimeOffset windowStart,
            DateTimeOffset windowEnd,
            CancellationToken cancellationToken)
            => Task.FromResult(NextBatch);
    }

    private sealed class FakeCodeReceiver : ICodeReceiver
    {
        private readonly Func<AuthorizationCodeRequestUrl, AuthorizationCodeResponseUrl> _responder;

        public string RedirectUri => "http://127.0.0.1:54321/authorize/";

        public FakeCodeReceiver(Func<AuthorizationCodeRequestUrl, AuthorizationCodeResponseUrl> responder)
        {
            _responder = responder;
        }

        public Task<AuthorizationCodeResponseUrl> ReceiveCodeAsync(
            AuthorizationCodeRequestUrl url,
            CancellationToken taskCancellationToken)
            => Task.FromResult(_responder(url));
    }

    [Fact]
    public async Task SyncNowAsync_PushesLocalChangesAndPullsRemoteChanges()
    {
        var settingsService = new JsonSettingsService(Path.Combine(_tempDir, "settings.json"));
        var cacheStore = new JsonLocalCacheStore(Path.Combine(_tempDir, "cache.json"));
        var fakeClient = new FakeGoogleClientAdapter
        {
            NextBatch = new RemoteFetchBatch(
                [
                    new CalendarEventItem
                    {
                        RemoteId = "g-remote-1",
                        Summary = "원격 일정",
                        StartLocal = new DateTime(2026, 12, 22, 14, 0, 0),
                        EndLocal = new DateTime(2026, 12, 22, 15, 0, 0),
                        RemoteUpdatedUtc = DateTime.UtcNow
                    }
                ],
                [],
                "next-token-abc",
                false)
        };

        var local = await cacheStore.UpsertLocalEventAsync(new CalendarEventItem
        {
            Summary = "로컬 새 일정",
            StartLocal = new DateTime(2026, 12, 16, 11, 0, 0),
            EndLocal = new DateTime(2026, 12, 16, 12, 0, 0)
        });

        var syncService = new GoogleCalendarSyncService(cacheStore, settingsService, fakeClient);
        await syncService.InitializeAsync();
        var result = await syncService.SyncNowAsync();

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.PushedCount);
        Assert.Equal(1, result.PulledCount);
        Assert.Single(fakeClient.Inserted);
        Assert.Empty(await cacheStore.GetPendingQueueAsync());
        Assert.Equal("user@example.com", syncService.CurrentStatus.SignedInEmail);

        var updatedLocal = await cacheStore.GetEventByLocalIdAsync(local.LocalId);
        Assert.Equal("g-100", updatedLocal?.RemoteId);
        Assert.Equal(EventSyncState.Synced, updatedLocal?.SyncState);

        var pulledEvents = await cacheStore.GetEventsForDateAsync(new DateTime(2026, 12, 22));
        Assert.Single(pulledEvents);
        Assert.Equal("원격 일정", pulledEvents[0].Summary);
    }

    [Fact]
    public async Task SyncNowAsync_OnNetworkError_KeepsQueueAndRecordsRetry()
    {
        var settingsService = new JsonSettingsService(Path.Combine(_tempDir, "settings.json"));
        var cacheStore = new JsonLocalCacheStore(Path.Combine(_tempDir, "cache_err.json"));
        var fakeClient = new FakeGoogleClientAdapter { ThrowOnInsert = true };

        await cacheStore.UpsertLocalEventAsync(new CalendarEventItem
        {
            Summary = "오프라인 일정",
            StartLocal = new DateTime(2026, 12, 16, 11, 0, 0),
            EndLocal = new DateTime(2026, 12, 16, 12, 0, 0)
        });

        var syncService = new GoogleCalendarSyncService(cacheStore, settingsService, fakeClient);
        await syncService.InitializeAsync();
        var result = await syncService.SyncNowAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(SyncStateKind.Error, syncService.CurrentStatus.State);

        var queue = await cacheStore.GetPendingQueueAsync();
        var item = Assert.Single(queue);
        Assert.Equal(1, item.RetryCount);
        Assert.Contains("Simulated network error", item.LastError);
    }

    [Fact]
    public async Task DisconnectAsync_RevokesTokenAndResetsStatus()
    {
        var settingsService = new JsonSettingsService(Path.Combine(_tempDir, "settings.json"));
        var cacheStore = new JsonLocalCacheStore(Path.Combine(_tempDir, "cache_disc.json"));
        var fakeClient = new FakeGoogleClientAdapter();

        var syncService = new GoogleCalendarSyncService(cacheStore, settingsService, fakeClient);
        await syncService.InitializeAsync();
        Assert.True(syncService.CurrentStatus.IsAuthenticated);

        await syncService.DisconnectAsync();

        Assert.Equal(1, fakeClient.ClearCredentialCalls);
        Assert.False(syncService.CurrentStatus.IsAuthenticated);
        Assert.Null(syncService.CurrentStatus.SignedInEmail);
        Assert.Equal(SyncStateKind.AuthRequired, syncService.CurrentStatus.State);
    }

    [Fact]
    public async Task CsrfProtectedLoopbackCodeReceiver_RejectsMismatchedStateAndAcceptsMatchingState()
    {
        var attackerReceiver = new CsrfProtectedLoopbackCodeReceiver(
            new FakeCodeReceiver(url => new AuthorizationCodeResponseUrl
            {
                Code = "auth-code-1",
                State = "forged-state"
            }));

        var req1 = new GoogleAuthorizationCodeRequestUrl(new Uri("https://accounts.google.com/o/oauth2/v2/auth"))
        {
            ClientId = "client-id",
            RedirectUri = attackerReceiver.RedirectUri
        };

        await Assert.ThrowsAsync<SecurityException>(() => attackerReceiver.ReceiveCodeAsync(req1, CancellationToken.None));

        string? capturedState = null;
        var validReceiver = new CsrfProtectedLoopbackCodeReceiver(
            new FakeCodeReceiver(url =>
            {
                capturedState = url.State;
                return new AuthorizationCodeResponseUrl
                {
                    Code = "auth-code-2",
                    State = url.State
                };
            }));

        var req2 = new GoogleAuthorizationCodeRequestUrl(new Uri("https://accounts.google.com/o/oauth2/v2/auth"))
        {
            ClientId = "client-id",
            RedirectUri = validReceiver.RedirectUri
        };

        var response = await validReceiver.ReceiveCodeAsync(req2, CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(capturedState));
        Assert.Equal("auth-code-2", response.Code);
        Assert.Equal(capturedState, response.State);
    }

    [Fact]
    public void DesktopMousePassThroughService_DoubleClickMatch_RespectsTimeSpaceAndDate()
    {
        var date = new DateTime(2026, 12, 16);

        Assert.True(DesktopMousePassThroughService.IsDoubleClickMatch(
            hasPreviousClick: true,
            previousTimeMs: 1000,
            previousX: 200,
            previousY: 300,
            previousDate: date,
            currentTimeMs: 1250,
            currentX: 202,
            currentY: 299,
            currentDate: date,
            maxDoubleClickMs: 500,
            maxDeltaX: 4,
            maxDeltaY: 4));

        // Exceeds time threshold
        Assert.False(DesktopMousePassThroughService.IsDoubleClickMatch(
            true, 1000, 200, 300, date,
            1600, 200, 300, date, 500, 4, 4));

        // Exceeds spatial threshold (e.g. drag / separate clicks)
        Assert.False(DesktopMousePassThroughService.IsDoubleClickMatch(
            true, 1000, 200, 300, date,
            1200, 220, 300, date, 500, 4, 4));

        // Different date cell
        Assert.False(DesktopMousePassThroughService.IsDoubleClickMatch(
            true, 1000, 200, 300, date,
            1200, 200, 300, date.AddDays(1), 500, 4, 4));
    }
}
