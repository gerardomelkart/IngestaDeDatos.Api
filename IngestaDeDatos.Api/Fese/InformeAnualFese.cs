using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace IngestaDeDatos.Api.Fese;

internal sealed record FilaAnualFese(int Anio, string Codigo, string Procedencia, string Region,
    string Estado, string Centro, string Tipo, string Incidente, long Enero, long Febrero, long Marzo,
    long Abril, long Mayo, long Junio, long Julio, long Agosto, long Septiembre, long Octubre, long Noviembre,
    long Diciembre);

internal static class InformeAnualFese
{
    public static async Task<(byte[] Archivo, int Filas)> Generar(IAsyncEnumerable<FilaAnualFese> filas, CancellationToken ct)
    {
        using var salida = new MemoryStream();
        var contador = 1;
        using (var documento = SpreadsheetDocument.Create(salida, SpreadsheetDocumentType.Workbook))
        {
            var libro = documento.AddWorkbookPart();
            libro.Workbook = new Workbook();
            var hoja = libro.AddNewPart<WorksheetPart>();
            libro.Workbook.AppendChild(new Sheets()).Append(new Sheet
            {
                Id = libro.GetIdOfPart(hoja), SheetId = 1, Name = "Sheet1"
            });

            using var escritor = OpenXmlWriter.Create(hoja);
            escritor.WriteStartElement(new Worksheet());
            escritor.WriteStartElement(new SheetData());
            string[] cabecera = ["Código", "Año", "Procedencia", "Region", "Estado", "Centro", "Tipo", "Incidente",
                .. Enumerable.Range(1, 12).Select(m => CultureInfo.GetCultureInfo("es-MX").TextInfo.ToTitleCase(ExportacionesFese.Mes(m)))];
            escritor.WriteElement(new Row(cabecera.Select(Texto)));

            await foreach (var fila in filas.WithCancellation(ct))
            {
                ct.ThrowIfCancellationRequested();
                if (++contador > 1_048_576)
                    throw new ArgumentException("El corte supera el límite de filas de Excel.");
                escritor.WriteElement(new Row(
                    Texto(fila.Codigo), Numero(fila.Anio), Texto(fila.Procedencia), Texto(fila.Region),
                    Texto(fila.Estado), Texto(fila.Centro), Texto(fila.Tipo), Texto(fila.Incidente),
                    Numero(fila.Enero), Numero(fila.Febrero), Numero(fila.Marzo), Numero(fila.Abril),
                    Numero(fila.Mayo), Numero(fila.Junio), Numero(fila.Julio), Numero(fila.Agosto),
                    Numero(fila.Septiembre), Numero(fila.Octubre), Numero(fila.Noviembre), Numero(fila.Diciembre)));
            }
            escritor.WriteEndElement();
            escritor.WriteEndElement();
            libro.Workbook.Save();
        }
        return (salida.ToArray(), contador - 1);
    }

    private static Cell Texto(string valor) => new(new InlineString(new Text(valor)
    {
        Space = SpaceProcessingModeValues.Preserve
    })) { DataType = CellValues.InlineString };

    private static Cell Numero(long valor) => new()
    {
        DataType = CellValues.Number,
        CellValue = new CellValue(valor.ToString(CultureInfo.InvariantCulture))
    };
}
