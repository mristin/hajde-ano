using HajdeAno.Core.Llm;
using HajdeAno.Core.Storage;

namespace HajdeAno.App.Services;

/// <summary>Shared state of the running application.</summary>
public sealed class AppServices(string dataDirectory) : IDisposable
{
    public string DataDirectory { get; } = dataDirectory;

    public AppSettings Settings { get; private set; } = AppSettings.Load(dataDirectory);

    public ModelService Models { get; } = new();

    /// <summary>Optional extractor override (used for screenshots and tests).</summary>
    public IEntityExtractor? ExtractorOverride { get; set; }

    /// <summary>The open session, or null while the session picker is shown.</summary>
    public Session? Session { get; set; }

    public void SaveSettings() => Settings.Save(DataDirectory);

    public void Dispose()
    {
        Session?.Dispose();
        Models.Dispose();
    }
}

/// <summary>Abstraction over clipboard and file dialogs so view models stay testable.</summary>
public interface IUiServices
{
    Task SetClipboardTextAsync(string text);

    /// <summary>Ask for documents to add to a case (text, Markdown, PDF); empty if cancelled.</summary>
    Task<IReadOnlyList<string>> PickInputFilesAsync();

    /// <summary>Ask where to save a text file; returns null if cancelled.</summary>
    Task<string?> PickSaveTextFileAsync(string suggestedName);

    /// <summary>Ask where to save an anonymized PDF; returns null if cancelled.</summary>
    Task<string?> PickSavePdfFileAsync(string suggestedName);

    /// <summary>Ask for an answer to restore (Word, text or Markdown).</summary>
    Task<string?> PickAnswerFileAsync();

    /// <summary>Ask where to save a restored Word document; returns null if cancelled.</summary>
    Task<string?> PickSaveWordFileAsync(string suggestedName);

    /// <summary>Ask for a folder (for a session); returns null if cancelled.</summary>
    Task<string?> PickFolderAsync(string title);
}
