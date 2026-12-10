using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace IngestaDeDatos.Api.Fese;

internal static class InformeAnualFese
{
    public static byte[] Generar(IEnumerable<FilaRdsFese> filas, CancellationToken ct)
    {
        using var salida = new MemoryStream();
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

            var contador = 1;
            foreach (var anio in filas.GroupBy(x => x.Periodo.Year).OrderBy(g => g.Key))
            {
                // Las filas web no incluyen los metadatos originales del RDS.
                var integraWeb = anio.Any(x => x.FechaOriginal is null && x.MesLargo is null);
                var nombresNormalizados = new Dictionary<string, string>(StringComparer.Ordinal);
                string ClaveNombre(string centro)
                {
                    if (!nombresNormalizados.TryGetValue(centro, out var clave))
                    {
                        clave = LectorFese.Normalizar(centro);
                        nombresNormalizados.Add(centro, clave);
                    }
                    return clave;
                }

                var grupos = anio.GroupBy(x => new
                {
                    x.Codigo,
                    Estado = integraWeb ? ClaveNombre(x.Estado) : x.Estado.ToUpperInvariant(),
                    Centro = integraWeb ? ClaveNombre(x.Centro) : x.Centro,
                    Procedencia = integraWeb ? "" : x.Procedencia,
                    Region = integraWeb ? "" : x.Region,
                    Tipo = integraWeb ? "" : x.Tipo,
                    Incidente = integraWeb ? "" : x.Incidente
                }).OrderBy(g => g.Key.Codigo, StringComparer.Ordinal);

                var catalogoHistorico = integraWeb
                    ? anio.Where(x => x.FechaOriginal is not null || x.MesLargo is not null)
                        .GroupBy(x => x.Codigo).ToDictionary(g => g.Key, g => g.First())
                    : null;

                foreach (var grupo in grupos)
                {
                    ct.ThrowIfCancellationRequested();
                    if (++contador > 1_048_576)
                        throw new ArgumentException("El corte supera el límite de filas de Excel.");

                    var representante = grupo.FirstOrDefault(x => x.FechaOriginal is not null || x.MesLargo is not null)
                        ?? grupo.First();
                    var incidente = representante;
                    if (integraWeb && catalogoHistorico!.TryGetValue(grupo.Key.Codigo, out var historico))
                        incidente = historico;

                    var meses = new long[12];
                    foreach (var dato in grupo) meses[dato.Periodo.Month - 1] += dato.Total;
                    escritor.WriteElement(new Row(
                        Texto(representante.Codigo), Numero(anio.Key), Texto(incidente.Procedencia), Texto(representante.Region),
                        Texto(representante.Estado.ToUpperInvariant()), Texto(representante.Centro), Texto(incidente.Tipo), Texto(incidente.Incidente),
                        Numero(meses[0]), Numero(meses[1]), Numero(meses[2]), Numero(meses[3]),
                        Numero(meses[4]), Numero(meses[5]), Numero(meses[6]), Numero(meses[7]),
                        Numero(meses[8]), Numero(meses[9]), Numero(meses[10]), Numero(meses[11])));
                }
            }
            escritor.WriteEndElement();
            escritor.WriteEndElement();
            libro.Workbook.Save();
        }
        return salida.ToArray();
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
