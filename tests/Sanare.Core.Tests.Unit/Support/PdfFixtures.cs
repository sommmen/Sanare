using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Sanare.Core.Tests.Unit.Support;

/// <summary>Builds small PDFs in memory, so no binary fixture is committed.</summary>
internal static class PdfFixtures
{
    /// <summary>A one-page PDF with a text layer: one row per argument, cells separated by <c>|</c> and placed in columns well apart.</summary>
    public static byte[] Table(params string[] rows) => Build([.. rows.Select(row => row.Split('|'))]);

    /// <summary>A one-page PDF with no text at all, as a scanned document without OCR would be.</summary>
    public static byte[] Blank()
    {
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        return builder.Build();
    }

    private static byte[] Build(string[][] rows)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        var y = 780.0;
        foreach (var row in rows)
        {
            for (var column = 0; column < row.Length; column++)
            {
                page.AddText(row[column], 10, new PdfPoint(50 + (column * 150), y), font);
            }

            y -= 16;
        }

        return builder.Build();
    }
}
