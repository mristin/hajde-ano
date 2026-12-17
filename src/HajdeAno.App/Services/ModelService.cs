using HajdeAno.Core.Llm;
using HajdeAno.Core.Storage;
using HajdeAno.Ner;

namespace HajdeAno.App.Services;

/// <summary>
/// Owns the detection model that is bundled with the application. It is loaded once, on the
/// first detection, and kept in memory.
/// </summary>
public sealed class ModelService : IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private NerEntityExtractor? _extractor;
    private int _loadedThreads;

    public bool IsLoaded => _extractor is not null;

    /// <summary>
    /// Get the extractor, loading the model if needed. Throws
    /// <see cref="FileNotFoundException"/> if the model is missing from the installation.
    /// </summary>
    public async Task<IEntityExtractor> GetAsync(AppSettings settings, CancellationToken ct)
    {
        if (!NerEntityExtractor.IsAvailable())
        {
            throw new FileNotFoundException(
                "The model is missing from the installation. Please reinstall the application.",
                NerEntityExtractor.DefaultDirectory
            );
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (_extractor is not null && _loadedThreads == settings.Threads)
            {
                return _extractor;
            }

            Unload();
            var threads = settings.Threads;
            _extractor = await Task.Run(() => NerEntityExtractor.Load(null, threads), ct);
            _loadedThreads = threads;
            return _extractor;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>True if the model is already in memory for these settings.</summary>
    public bool IsLoadedFor(AppSettings settings) =>
        _extractor is not null && _loadedThreads == settings.Threads;

    /// <summary>Human-readable description of the model.</summary>
    public static string Describe() =>
        NerEntityExtractor.IsAvailable()
            ? "Model: built-in (multilingual MiniLM), runs on this computer"
            : "The model is missing from the installation. Please reinstall the application.";

    public void Unload()
    {
        _extractor?.Dispose();
        _extractor = null;
    }

    public void Dispose()
    {
        Unload();
        _lock.Dispose();
    }
}
