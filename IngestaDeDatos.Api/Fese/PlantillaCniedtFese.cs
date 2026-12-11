using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace IngestaDeDatos.Api.Fese;

internal static class PlantillaCniedtFese
{
    private static string Clave(string nombre) => LectorFese.Normalizar(nombre) switch
    {
        "ESTADO DE MEXICO" => "MEXICO",
        "COAHUILA DE ZARAGOZA" => "COAHUILA",
        "MICHOACAN DE OCAMPO" => "MICHOACAN",
        "VERACRUZ DE IGNACIO DE LA LLAVE" => "VERACRUZ",
        var clave => clave
    };

    public static int LeerAnio(SpreadsheetDocument documento)
    {
        try
        {
            var libro = documento.WorkbookPart;
            var hoja = libro?.Workbook.Descendants<Sheet>().SingleOrDefault(x => x.Name?.Value == "Llamadas 911");
            if (libro is null || hoja?.Id?.Value is not string id)
                throw new ArgumentException("La plantilla debe incluir la pestaña Llamadas 911.");
            var parte = (WorksheetPart)libro.GetPartById(id);
            var celda = parte.Worksheet.Descendants<Cell>().FirstOrDefault(x => x.CellReference?.Value == "A1");
            var titulo = celda?.InnerText ?? "";
            if (celda?.DataType?.Value == CellValues.SharedString
                && int.TryParse(titulo, out var indice))
                titulo = libro.SharedStringTablePart?.SharedStringTable.Elements<SharedStringItem>()
                    .ElementAtOrDefault(indice)?.InnerText ?? "";
            var coincidencias = System.Text.RegularExpressions.Regex.Matches(titulo, @"\b(?:20[0-9]{2}|2100)\b");
            if (coincidencias.Count != 1)
                throw new ArgumentException("Indique el año en el encabezado A1 de Llamadas 911.");
            return int.Parse(coincidencias[0].Value, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or IOException or System.Xml.XmlException)
        {
            throw new ArgumentException("No se pudo abrir la plantilla CNIEDT.", ex);
        }
    }

    public static void Llenar(SpreadsheetDocument documento, List<TotalCniedt> datos,
        List<EntidadFese> entidades, DateTime periodo)
    {
        try
        {
            var libro = documento.WorkbookPart ?? throw new ArgumentException("El archivo no contiene un libro.");
            var hoja = libro.Workbook.Descendants<Sheet>().SingleOrDefault(x => x.Name?.Value == "Llamadas 911");
            if (hoja?.Id?.Value is not string id)
                throw new ArgumentException("La plantilla debe incluir la pestaña Llamadas 911.");
            var parte = (WorksheetPart)libro.GetPartById(id);
            var filas = parte.Worksheet.GetFirstChild<SheetData>()!.Elements<Row>().ToDictionary(r => r.RowIndex!.Value);
            var compartidos = libro.SharedStringTablePart?.SharedStringTable.Elements<SharedStringItem>().ToArray() ?? [];
            string Leer(Cell? celda) => celda?.DataType?.Value == CellValues.SharedString
                ? compartidos[int.Parse(celda!.CellValue!.Text, CultureInfo.InvariantCulture)].InnerText
                : celda?.InnerText ?? "";

            var encabezado = filas.GetValueOrDefault(1u)?.Elements<Cell>().FirstOrDefault(c => c.CellReference?.Value == "A1");
            if (!Leer(encabezado).Contains(periodo.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                throw new ArgumentException("El año de la plantilla no coincide con el corte.");
            var columna = (char)('A' + periodo.Month);
            var mes = filas.GetValueOrDefault(2u)?.Elements<Cell>().SingleOrDefault(c => c.CellReference?.Value == $"{columna}2");
            if (Clave(Leer(mes)) != Clave(ExportacionesFese.Mes(periodo.Month)))
                throw new ArgumentException("La columna del mes no coincide con el formato CNIEDT.");

            var catalogo = entidades.ToDictionary(x => Clave(x.Nombre), x => x.IdEntidad);
            var totales = datos.Where(x => x.Mes == periodo.Month)
                .ToDictionary(x => x.IdEntidad, x => x.Total);
            if (totales.Count == 0) throw new ArgumentException("El mes seleccionado no tiene entregas aceptadas.");

            void Escribir(Row fila, uint indice, long? total)
            {
                var referencia = $"{columna}{indice}";
                var celdas = fila.Elements<Cell>();
                var destino = celdas.FirstOrDefault(c => c.CellReference?.Value == referencia);
                if (destino is null)
                {
                    if (!total.HasValue) return;
                    destino = new Cell { CellReference = referencia };
                    fila.InsertBefore(destino, celdas.FirstOrDefault(c => c.CellReference?.Value is string r &&
                        r.Length > 1 && (char.IsLetter(r[1]) || r[0] > columna)));
                }
                // No dejar valores o fórmulas obsoletas en un mes sin entrega.
                destino.CellFormula = null;
                destino.InlineString = null;
                if (total.HasValue)
                {
                    destino.DataType = CellValues.Number;
                    destino.CellValue = new CellValue(total.Value.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    destino.DataType = null;
                    destino.CellValue = null;
                }
            }

            var vistas = new HashSet<int>();
            for (uint indice = 3; indice <= 34; indice++)
            {
                if (!filas.TryGetValue(indice, out var fila)
                    || !catalogo.TryGetValue(Clave(Leer(fila.Elements<Cell>().FirstOrDefault(c => c.CellReference?.Value == $"A{indice}"))), out var entidad)
                    || !vistas.Add(entidad))
                    throw new ArgumentException($"Revise la entidad de la fila {indice} en Llamadas 911.");
                Escribir(fila, indice, totales.TryGetValue(entidad, out var total) ? total : null);
            }
            if (!filas.TryGetValue(35, out var nacional))
                throw new ArgumentException("La plantilla no contiene la fila 35 del total nacional.");
            Escribir(nacional, 35, vistas.Count == 32 && vistas.All(totales.ContainsKey)
                ? vistas.Sum(e => totales[e]) : null);
            parte.Worksheet.Save();
            if (libro.CalculationChainPart is { } cadena) libro.DeletePart(cadena);
            var calculo = libro.Workbook.CalculationProperties ??= new CalculationProperties();
            calculo.FullCalculationOnLoad = true;
            libro.Workbook.Save();
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or IOException or System.Xml.XmlException)
        {
            throw new ArgumentException("No se pudo abrir la plantilla CNIEDT.", ex);
        }
    }
}
