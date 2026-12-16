using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KKotCalendarWidget.Models;

namespace KKotCalendarWidget.Services;

public sealed class JsonSettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WidgetSettings Current { get; private set; } = new();
    public event EventHandler<WidgetSettings>? SettingsChanged;

    public JsonSettingsService(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? AppPaths.SettingsFilePath
            : filePath;
    }

    public async Task<WidgetSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_filePath))
            {
                Current = new WidgetSettings();
                Current.Normalize();
                return Current.Clone();
            }

            await using var stream = File.OpenRead(_filePath);
            var loaded = await JsonSerializer.DeserializeAsync<WidgetSettings>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            Current = loaded ?? new WidgetSettings();
            Current.Normalize();
            return Current.Clone();
        }
        catch (JsonException)
        {
            Current = new WidgetSettings();
            Current.Normalize();
            return Current.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(WidgetSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var copy = settings.Clone();
        copy.Normalize();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = _filePath + ".tmp";
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, copy, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
            }

            File.Move(tempPath, _filePath, overwrite: true);
            Current = copy;
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(this, copy.Clone());
    }
}
