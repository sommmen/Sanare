using Microsoft.Playwright;

namespace Sanare.ScriptHost;

/// <summary>
/// The files a caller handed to the script. A script attaches one to a file input by name; the bytes are given to the browser
/// from memory, so no host path is ever known to the script, and <c>SetInputFiles</c> itself stays refused in script code.
/// </summary>
public sealed class ScriptFiles
{
    private readonly Dictionary<string, ScriptFilePayload> _files;

    internal ScriptFiles(IEnumerable<ScriptFilePayload> files) =>
        _files = files.ToDictionary(file => file.Name, StringComparer.Ordinal);

    /// <summary>Gets the names of the files that can be attached.</summary>
    public IReadOnlyCollection<string> Names => _files.Keys;

    /// <summary>Attaches the file named <paramref name="name"/> to the file input <paramref name="input"/>.</summary>
    /// <param name="input">The file input.</param>
    /// <param name="name">The name the caller gave the file.</param>
    /// <exception cref="KeyNotFoundException">No file has that name.</exception>
    public async Task AttachAsync(ILocator input, string name)
    {
        if (!_files.TryGetValue(name, out var file))
        {
            throw new KeyNotFoundException($"No file input named '{name}'; available: {(_files.Count == 0 ? "none" : string.Join(", ", _files.Keys.Order(StringComparer.Ordinal)))}");
        }

        await input.SetInputFilesAsync(new FilePayload { Name = file.FileName, MimeType = file.MimeType, Buffer = file.Content }).ConfigureAwait(false);
    }
}
