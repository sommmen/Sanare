using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace Sanare.ScriptHost;

/// <summary>Reads the text layer of a PDF into lines, so a table row of a text-based PDF stays one line.</summary>
internal static class PdfTextReader
{
    private const float ColumnGapInEm = 0.6f;

    private const float SameLineInEm = 0.5f;

    private static ReadOnlySpan<byte> Magic => "%PDF-"u8;

    /// <summary>Returns the text of <paramref name="content"/>; throws <see cref="InvalidOperationException"/> when it is not a readable PDF or holds no text.</summary>
    /// <param name="source">Where the PDF came from, for error messages.</param>
    /// <param name="content">The PDF bytes.</param>
    /// <param name="cancellationToken">Cancels the read between pages.</param>
    public static PdfText Read(Uri source, byte[] content, CancellationToken cancellationToken)
    {
        if (!HasPdfHeader(content))
        {
            throw new InvalidOperationException($"The response from {source} is not a PDF document.");
        }

        List<string> pages = [];
        try
        {
            using var document = PdfDocument.Open(content);
            foreach (var page in document.GetPages())
            {
                cancellationToken.ThrowIfCancellationRequested();
                pages.Add(string.Join('\n', Lines(page)));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            throw new InvalidOperationException($"The PDF from {source} could not be read: {exception.Message}", exception);
        }

        if (pages.All(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException($"The PDF from {source} has no text layer (it is probably a scanned image), so there is no text to read.");
        }

        return new PdfText(string.Join("\n\n", pages), pages);
    }

    private static bool HasPdfHeader(byte[] content)
    {
        // Readers accept the header anywhere in the first 1024 bytes.
        var head = content.AsSpan(0, Math.Min(content.Length, 1024));
        return head.IndexOf(Magic) >= 0;
    }

    private static IEnumerable<string> Lines(Page page)
    {
        // Words sit on a row by their baseline and font size, not their glyph box: a hyphen's box floats above the baseline.
        var words = page.GetWords()
            .Where(word => !string.IsNullOrWhiteSpace(word.Text) && word.Letters.Count > 0)
            .Select(word => (Word: word, Baseline: word.Letters.Average(letter => letter.StartBaseLine.Y), Size: Math.Max(word.Letters.Max(letter => (double)letter.PointSize), 1)))
            .ToList();
        var rows = new List<(double Baseline, double Size, List<(Word Word, double Size)> Words)>();
        foreach (var (word, baseline, size) in words.OrderByDescending(word => word.Baseline))
        {
            var row = rows.FindIndex(row => Math.Abs(row.Baseline - baseline) <= Math.Min(row.Size, size) * SameLineInEm);
            if (row >= 0)
            {
                rows[row].Words.Add((word, size));
            }
            else
            {
                rows.Add((baseline, size, [(word, size)]));
            }
        }

        foreach (var (_, _, rowWords) in rows.OrderByDescending(row => row.Baseline))
        {
            var line = new StringBuilder();
            (Word Word, double Size)? previous = null;
            foreach (var current in rowWords.OrderBy(entry => entry.Word.BoundingBox.Left))
            {
                if (previous is { } before)
                {
                    var gap = current.Word.BoundingBox.Left - before.Word.BoundingBox.Right;
                    line.Append(gap > Math.Max(before.Size, current.Size) * ColumnGapInEm ? '\t' : ' ');
                }

                line.Append(current.Word.Text);
                previous = current;
            }

            yield return line.ToString();
        }
    }
}