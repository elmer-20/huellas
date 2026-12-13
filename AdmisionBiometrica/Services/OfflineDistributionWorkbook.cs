using System.IO.Compression;
using System.IO;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace AdmisionBiometrica.Services;

internal static class OfflineDistributionWorkbook
{
    internal sealed record Row(int Number, string Dni, string Nombres, string Pabellon, string Aula, string Programa);
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    internal static byte[] CreateTemplate()
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            Write(zip, "[Content_Types].xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>
                """);
            Write(zip, "_rels/.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>
                """);
            Write(zip, "xl/workbook.xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Distribucion" sheetId="1" r:id="rId1"/></sheets></workbook>
                """);
            Write(zip, "xl/_rels/workbook.xml.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/></Relationships>
                """);
            string[] headers = ["DNI", "Nombres completos", "Pabellón", "Aula", "Programa de estudios"];
            var cells = string.Join("", headers.Select((header, index) =>
                $"<c r=\"{Column(index + 1)}1\" t=\"inlineStr\"><is><t>{SecurityElement.Escape(header)}</t></is></c>"));
            Write(zip, "xl/worksheets/sheet1.xml", $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\">{cells}</row></sheetData></worksheet>");
        }
        return output.ToArray();
    }

    internal static IReadOnlyList<Row> Read(string path)
    {
        using var file = File.OpenRead(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml")
            ?? throw new InvalidDataException("El Excel no contiene la hoja de distribución.");
        XDocument? shared = zip.GetEntry("xl/sharedStrings.xml") is { } sharedEntry
            ? XDocument.Load(sharedEntry.Open()) : null;
        using var sheetStream = sheetEntry.Open();
        var sheet = XDocument.Load(sheetStream);
        var rows = sheet.Descendants(Main + "row").ToArray();
        if (rows.Length == 0) throw new InvalidDataException("El Excel está vacío.");
        var header = Cells(rows[0], shared);
        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (column, value) in header)
            columns[Normalize(value)] = column;
        int Find(params string[] names)
        {
            foreach (string name in names)
                if (columns.TryGetValue(Normalize(name), out int index)) return index;
            return -1;
        }
        int dniColumn = Find("DNI", "Nro Doc", "Documento");
        int nameColumn = Find("Nombres completos", "Nombres");
        int buildingColumn = Find("Pabellón", "Pabellon");
        int roomColumn = Find("Aula");
        int programColumn = Find("Programa de estudios", "Programa");
        if (new[] { dniColumn, nameColumn, buildingColumn, roomColumn, programColumn }.Any(index => index < 0))
            throw new InvalidDataException("El Excel debe tener las columnas DNI, Nombres completos, Pabellón, Aula y Programa de estudios.");

        var result = new List<Row>();
        foreach (var row in rows.Skip(1))
        {
            var cells = Cells(row, shared);
            string Get(int column) => cells.GetValueOrDefault(column, "").Trim();
            if (Enumerable.Range(1, 5).All(index => Get(index).Length == 0)) continue;
            int.TryParse((string?)row.Attribute("r"), out int number);
            result.Add(new Row(number, Get(dniColumn), Get(nameColumn), Get(buildingColumn), Get(roomColumn), Get(programColumn)));
        }
        return result;
    }

    private static Dictionary<int, string> Cells(XElement row, XDocument? shared)
    {
        var values = new Dictionary<int, string>();
        foreach (var cell in row.Elements(Main + "c"))
        {
            string reference = (string?)cell.Attribute("r") ?? "";
            int column = ColumnIndex(reference);
            if (column <= 0) continue;
            string value = (string?)cell.Attribute("t") switch
            {
                "inlineStr" => string.Concat(cell.Descendants(Main + "t").Select(item => item.Value)),
                "s" when int.TryParse(cell.Element(Main + "v")?.Value, out int index)
                    => string.Concat(shared?.Descendants(Main + "si").ElementAtOrDefault(index)?.Descendants(Main + "t").Select(item => item.Value) ?? []),
                _ => cell.Element(Main + "v")?.Value ?? "",
            };
            values[column] = value;
        }
        return values;
    }

    private static string Normalize(string value)
    {
        string decomposed = value.Trim().ToUpperInvariant().Normalize(NormalizationForm.FormD);
        return string.Concat(decomposed.Where(character =>
            System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.NonSpacingMark
            && char.IsLetterOrDigit(character)));
    }

    private static int ColumnIndex(string reference)
    {
        int value = 0;
        foreach (char character in reference)
        {
            if (!char.IsLetter(character)) break;
            value = value * 26 + char.ToUpperInvariant(character) - 'A' + 1;
        }
        return value;
    }

    private static string Column(int index)
    {
        var value = new StringBuilder();
        while (index > 0) { index--; value.Insert(0, (char)('A' + index % 26)); index /= 26; }
        return value.ToString();
    }

    private static void Write(ZipArchive zip, string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
