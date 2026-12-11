using ClosedXML.Excel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace IngestaDeDatos.Api.Fese;

public sealed class LectorFese
{
    public static string Normalizar(string texto)
    {
        var limpio = new string(texto.Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
        return Regex.Replace(limpio.ToUpperInvariant(), @"[^A-Z0-9]+", " ").Trim();
    }

    public static string ClaveCentro(string nombre, IReadOnlyDictionary<string, string> centros)
    {
        var clave = Normalizar(nombre);
        return Normalizar(centros.TryGetValue(clave, out var canonico) ? canonico : nombre);
    }

    private static string EntidadClave(string nombre) => Normalizar(nombre) switch
    {
        "DISTRITO FEDERAL" or "CDMX" => "CIUDAD DE MEXICO",
        "ESTADO DE MEXICO" => "MEXICO",
        "COAHUILA DE ZARAGOZA" => "COAHUILA",
        "MICHOACAN DE OCAMPO" => "MICHOACAN",
        "VERACRUZ DE IGNACIO DE LA LLAVE" => "VERACRUZ",
        var clave => clave
    };

    public LecturaFese Leer(byte[] archivo, IReadOnlyCollection<IncidenteFese> catalogo, string? entidadEsperada = null, DateTime? periodo = null, bool permitirAnioDistinto = false, IReadOnlyDictionary<string, string>? centros = null)
    {
        var filas = new List<FilaFese>();
        var errores = new List<string>();
        var avisos = new List<string>();
        var claves = catalogo.Select(x => x.Codigo).ToHashSet();
        var vistas = new HashSet<(string, int)>();
        var nombres = centros is null ? new Dictionary<string, string>() : centros.ToDictionary(x => x.Key, x => x.Value);
        using var stream = new MemoryStream(archivo);
        using var libro = new XLWorkbook(stream);
        foreach (var hoja in libro.Worksheets)
        {
            var ultima = hoja.LastRowUsed()?.RowNumber() ?? 0;
            if (ultima > 100000 || (hoja.LastColumnUsed()?.ColumnNumber() ?? 0) > 200)
            {
                errores.Add($"Hoja {hoja.Name}: excede el tamaño admitido (100000 filas, 200 columnas).");
                continue;
            }
            var cabecera = 0;
            var colCodigo = 0;
            var colTotal = 0;
            var colCentro = 0;
            foreach (var fila in hoja.RowsUsed().Where(r => r.RowNumber() <= 100))
            {
                var celdas = fila.CellsUsed().ToList();
                var codigo = celdas.FirstOrDefault(c => Normalizar(c.GetString()) is "ID" or "CODIGO" or "CODIGO INCIDENTE" or "CLAVE" or "CLAVE INCIDENTE");
                var cantidad = celdas.FirstOrDefault(c => Normalizar(c.GetString()) is "CANTIDAD" or "TOTAL" or "LLAMADAS" or "TOTAL LLAMADAS");
                if (codigo is null || cantidad is null) continue;
                cabecera = fila.RowNumber();
                colCodigo = codigo.Address.ColumnNumber;
                colTotal = cantidad.Address.ColumnNumber;
                colCentro = celdas.FirstOrDefault(c => Normalizar(c.GetString()) is "CENTRO" or "NOMBRE DEL CENTRO")?.Address.ColumnNumber ?? 0;
                break;
            }
            if (cabecera == 0)
            {
                var auxiliar = Normalizar(hoja.Name) is "PORTADA" or "PRESENTACION" or "INSTRUCCIONES" or "LISTA" or "DATOS" or "RESUMEN";
                if (ultima == 0 || auxiliar) continue;

                // El formato FESE V.2.0 declara el centro en B18/D18 y los
                // encabezados ID, Incidente, Cantidad en B19:D19. Si se
                // sobrescribe D19 con un número o se deja vacío, D sigue
                // siendo la columna de cantidades, no se debe omitir el centro.
                var centroDeclarado = hoja.Cell("D18").GetString().Trim();
                var formatoCentro = Normalizar(hoja.Cell("B18").GetString()) is "NOMBRE DEL CENTRO" or "NOMBRE CENTRO";
                if (formatoCentro && centroDeclarado.Length > 0)
                {
                    var tituloCantidad = hoja.Cell("D19").GetString().Trim();
                    if (Normalizar(hoja.Cell("B19").GetString()) != "ID"
                        || Normalizar(hoja.Cell("C19").GetString()) != "INCIDENTE"
                        || (tituloCantidad.Length > 0 && !decimal.TryParse(tituloCantidad,
                            NumberStyles.Number, CultureInfo.InvariantCulture, out _)))
                    {
                        errores.Add($"Hoja {hoja.Name}, centro {centroDeclarado}: no se identificaron las columnas de incidentes y cantidades. Corrija el formato; no se puede omitir un centro declarado.");
                        continue;
                    }
                    cabecera = 19;
                    colCodigo = 2;
                    colTotal = 4;
                    avisos.Add($"Hoja {hoja.Name}, centro {centroDeclarado}: encabezado Cantidad alterado o vacío en D19; se leyó la columna D del formato FESE.");
                }
                else
                {
                    avisos.Add($"Hoja {hoja.Name}: no se identificaron encabezados de incidentes. Esta hoja no se incluirá; revise que no corresponda a un centro omitido.");
                    continue;
                }
            }
            // Metadatos ausentes no imponen un diseño fijo; si están declarados, deben coincidir.
            foreach (var celda in hoja.Range(1, 1, Math.Max(1, cabecera - 1), Math.Min(hoja.LastColumnUsed()?.ColumnNumber() ?? 1, 30)).CellsUsed())
            {
                var etiqueta = Normalizar(celda.GetString());
                if (etiqueta is not ("ANO" or "MES" or "ENTIDAD" or "ESTADO" or "NOMBRE DE LA ENTIDAD FEDERATIVA")) continue;
                var valor = Enumerable.Range(1, 3).Select(i => hoja.Cell(celda.Address.RowNumber, celda.Address.ColumnNumber + i).GetString().Trim()).FirstOrDefault(x => x.Length > 0);
                if (string.IsNullOrEmpty(valor)) continue;
                if (periodo.HasValue && etiqueta == "ANO" && int.TryParse(valor, out var anio) && anio != periodo.Value.Year)
                {
                    if (permitirAnioDistinto)
                        avisos.Add($"{hoja.Name}: el año declarado ({anio}) no coincide. Se usará el corte {periodo.Value:yyyy-MM} autorizado por el superusuario.");
                    else
                        errores.Add($"{hoja.Name}: el año declarado no coincide con el seleccionado.");
                }
                if (periodo.HasValue && etiqueta == "MES")
                {
                    var mesDeclarado = int.TryParse(valor, out var numeroMes) ? numeroMes : Enumerable.Range(1, 12).FirstOrDefault(i => Normalizar(ExportacionesFese.Mes(i)) == Normalizar(valor));
                    if (mesDeclarado > 0 && mesDeclarado != periodo.Value.Month)
                        avisos.Add($"{hoja.Name}: el mes declarado no coincide con el seleccionado. La carga se registrará en el periodo {periodo.Value:yyyy-MM}.");
                }
                if (entidadEsperada is not null && etiqueta is "ENTIDAD" or "ESTADO" or "NOMBRE DE LA ENTIDAD FEDERATIVA")
                {
                    if (EntidadClave(valor) != EntidadClave(entidadEsperada))
                        errores.Add($"{hoja.Name}: la entidad declarada no coincide con la seleccionada.");
                }
            }
            var nombreCentro = "";
            foreach (var celda in hoja.Range(1, 1, cabecera, Math.Min(hoja.LastColumnUsed()?.ColumnNumber() ?? 1, 30)).CellsUsed())
            {
                if (Normalizar(celda.GetString()) is not ("NOMBRE DEL CENTRO" or "NOMBRE CENTRO")) continue;
                if (celda.Address.RowNumber == cabecera) continue;
                for (var i = 1; i <= 3; i++)
                {
                    var candidato = hoja.Cell(celda.Address.RowNumber, celda.Address.ColumnNumber + i).GetString().Trim();
                    if (candidato.Length == 0) continue;
                    nombreCentro = candidato;
                    break;
                }
                if (nombreCentro.Length > 0) break;
            }
            if (colCentro == 0 && nombreCentro.Length == 0)
            {
                errores.Add($"Hoja {hoja.Name}: no se identificó el nombre del centro; incluya la columna Centro o la etiqueta Nombre del Centro.");
                continue;
            }
            var inicioFilas = filas.Count;
            for (var n = cabecera + 1; n <= ultima; n++)
            {
                var textoCodigo = hoja.Cell(n, colCodigo).GetString().Trim();
                if (textoCodigo.Length == 0 || Normalizar(textoCodigo).StartsWith("TOTAL")) continue;
                if (!decimal.TryParse(textoCodigo, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var numeroCodigo) || numeroCodigo != decimal.Truncate(numeroCodigo))
                {
                    // Textos de sección no son filas de incidentes.
                    if (textoCodigo.Any(char.IsDigit)) errores.Add($"{hoja.Name}, fila {n}: código ilegible.");
                    continue;
                }
                if (numeroCodigo < 10000 || numeroCodigo > 99999)
                {
                    errores.Add($"{hoja.Name}, fila {n}: código fuera del catálogo.");
                    continue;
                }
                var codigo = (int)numeroCodigo;
                if (!claves.Contains(codigo))
                {
                    errores.Add($"{hoja.Name}, fila {n}: código {codigo} no registrado en el catálogo.");
                    continue;
                }
                var centro = colCentro > 0 ? hoja.Cell(n, colCentro).GetString().Trim() : nombreCentro;
                if (centro.Length is 0 or > 160)
                {
                    errores.Add($"{hoja.Name}, fila {n}: indique un centro de hasta 160 caracteres.");
                    continue;
                }
                var claveCentro = Normalizar(centro);
                if (claveCentro.Length == 0)
                {
                    errores.Add($"{hoja.Name}, fila {n}: el centro no contiene un nombre válido.");
                    continue;
                }
                if (nombres.TryGetValue(claveCentro, out var canonico))
                    centro = canonico;
                else
                    nombres.Add(claveCentro, centro);
                if (centro.Length > 160)
                {
                    errores.Add($"{hoja.Name}, fila {n}: el nombre canónico del centro excede 160 caracteres.");
                    continue;
                }
                var texto = hoja.Cell(n, colTotal).GetString().Trim();
                if (!decimal.TryParse(texto, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var total) || total < 0 || total != decimal.Truncate(total) || total > 999999999999L)
                {
                    avisos.Add($"{hoja.Name}, fila {n}: cantidad vacía o inválida; se registró como 0.");
                    total = 0;
                }
                if (!vistas.Add((Normalizar(centro), codigo)))
                {
                    errores.Add($"Centro {centro}: el código {codigo} aparece más de una vez. No se sumará automáticamente.");
                    continue;
                }
                filas.Add(new(centro, codigo, (long)total));
            }
            if (nombreCentro.Length > 0 && filas.Count == inicioFilas)
                errores.Add($"Hoja {hoja.Name}, centro {nombreCentro}: no se encontraron códigos de incidente legibles; no se puede omitir el centro.");
        }
        if (filas.Count == 0) errores.Add("No se encontraron incidentes legibles. Incluya código, cantidad y nombre del centro.");
        foreach (var centro in filas.GroupBy(x => Normalizar(x.Centro)))
        {
            var nombre = centro.First().Centro;
            if (centro.Count() < claves.Count) avisos.Add($"{nombre}: se recibieron {centro.Count()} de {claves.Count} códigos. Los no informados no se convertirán en cero.");
            if (centro.Sum(x => x.Total) == 0) avisos.Add($"{nombre}: el total del centro es cero.");
        }
        return new(filas, errores.Take(300).ToList(), avisos);
    }
}
