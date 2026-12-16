using System;
using System.Threading;
using System.Threading.Tasks;

namespace KKotCalendarWidget.Services;

public enum SyncStateKind
{
    AuthRequired,
    Idle,
    Syncing,
    Synced,
    Error
}

public sealed record SyncStatusSnapshot(
    SyncStateKind State,
    bool IsAuthenticated,
    string StatusText,
    DateTime? LastSyncUtc,
    int PendingQueueCount,
    string? LastError,
    string? SignedInEmail = null);

public sealed record SyncExecutionResult(
    bool Succeeded,
    int PushedCount,
    int PulledCount,
    int DeletedCount,
    int ConflictCount,
    string Message);

public interface ICalendarSyncService
{
    SyncStatusSnapshot CurrentStatus { get; }
    event EventHandler<SyncStatusSnapshot>? StatusChanged;

    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<bool> ConnectAsync(CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task<SyncExecutionResult> SyncNowAsync(CancellationToken cancellationToken = default);
}
