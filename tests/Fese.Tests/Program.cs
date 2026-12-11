using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using IngestaDeDatos.Api.Data;
using ClosedXML.Excel;
using IngestaDeDatos.Api.Fese;

var catalogo = new List<IncidenteFese> { new() { Codigo = 10101, Nombre = "Ejemplo", Categoria = "MÉDICO", Procedente = true } };
using var libro = new XLWorkbook();
var hoja = libro.AddWorksheet("Centro diferente");
hoja.Cell(4, 3).Value = "Centro";
hoja.Cell(4, 4).Value = "Código";
hoja.Cell(4, 5).Value = "Cantidad";
hoja.Cell(5, 3).Value = "Centro ficticio";
hoja.Cell(5, 4).Value = 10101;
hoja.Cell(5, 5).Value = 12;

var lector = new LectorFese();
var resultado = lector.Leer(Guardar(libro), catalogo);
Assert(resultado.Errores.Count == 0 && resultado.Filas.Single().Total == 12, "Lee encabezados desplazados y nombre libre de hoja");
hoja.Cell(5, 5).Clear();

resultado = lector.Leer(Guardar(libro), catalogo);
Assert(resultado.Errores.Count == 0 && resultado.Filas.Single().Total == 0 && resultado.Advertencias.Any(a => a.Contains("se registró como 0")), "Cantidad normalizada a cero con advertencia");
hoja.Cell(5, 5).Value = -1;

resultado = lector.Leer(Guardar(libro), catalogo);
Assert(resultado.Errores.Count == 0 && resultado.Filas.Single().Total == 0 && resultado.Advertencias.Any(a => a.Contains("se registró como 0")), "Cantidad normalizada a cero con advertencia");
hoja.Cell(5, 5).Value = 1.5;

resultado = lector.Leer(Guardar(libro), catalogo);
Assert(resultado.Errores.Count == 0 && resultado.Filas.Single().Total == 0 && resultado.Advertencias.Any(a => a.Contains("se registró como 0")), "Cantidad normalizada a cero con advertencia");
hoja.Cell(5, 5).Value = "1,5";
resultado = lector.Leer(Guardar(libro), catalogo);
Assert(resultado.Errores.Count == 0 && resultado.Filas.Single().Total == 0 && resultado.Advertencias.Any(a => a.Contains("se registró como 0")), "Cantidad normalizada a cero con advertencia");
hoja.Cell(5, 5).Value = 12;
hoja.Cell(6, 3).Value = "Centro ficticio";
hoja.Cell(6, 4).Value = 10101;
hoja.Cell(6, 5).Value = 5;
Assert(lector.Leer(Guardar(libro), catalogo).Errores.Count > 0, "No suma códigos duplicados");
hoja.Row(6).Clear();
hoja.Cell(1, 1).Value = "Año:";
hoja.Cell(1, 2).Value = 2025;
Assert(lector.Leer(Guardar(libro), catalogo, "Chiapas", new DateTime(2026, 9, 1)).Errores.Count > 0, "Rechaza periodo declarado distinto");
var superusuarioAnioDistinto = lector.Leer(Guardar(libro), catalogo, "Chiapas", new DateTime(2026, 9, 1), permitirAnioDistinto: true);
Assert(superusuarioAnioDistinto.Errores.Count == 0 && superusuarioAnioDistinto.Filas.Single().Total == 12 &&
    superusuarioAnioDistinto.Advertencias.Any(a => a.Contains("2026-09") && a.Contains("superusuario")),
    "El superusuario puede usar el corte actual con año declarado distinto");
hoja.Cell(1, 2).Value = 2026;
hoja.Cell(2, 1).Value = "Mes:";
hoja.Cell(2, 2).Value = "Agosto";
var mesDistinto = lector.Leer(Guardar(libro), catalogo, "Chiapas", new DateTime(2026, 9, 1));
Assert(mesDistinto.Errores.Count == 0 && mesDistinto.Filas.Count == 1 &&
    mesDistinto.Advertencias.Any(a => a.Contains("el mes declarado no coincide") && a.Contains("2026-09")),
    "La diferencia de mes se advierte y permite continuar con el periodo seleccionado");
hoja.Cell(2, 1).Clear();
hoja.Cell(2, 2).Clear();
var u = new IngestaDeDatos.Api.Models.UsuarioInfo { EsNacional = false, IdEntidad = 7 };
Assert(AccesoFese.Entidad(u, null) == 7, "El enlace conserva su entidad");
try { AccesoFese.Entidad(u, 1); throw new Exception("Se permitió otra entidad"); }
catch (UnauthorizedAccessException) { Console.WriteLine("OK: Impide otra entidad"); }
var entidades = Enumerable.Range(1, 32).Select(i => new EntidadFese(i, "Entidad " + i)).ToList();
var totales = new List<TotalCniedt> { new(1, 9, 12) };
using (var cniedt = new XLWorkbook(new MemoryStream(ExportacionesFese.Cniedt(totales, entidades, 2026))))
{
    Assert(cniedt.Worksheet("Llamadas 911").Cell(3, 10).GetValue<long>() == 12, "CNIEDT ubica septiembre en columna J");
    Assert(cniedt.Worksheet("Llamadas 911").Cell(4, 10).IsEmpty(), "CNIEDT no inventa ceros para entidades sin entrega");
    Assert(cniedt.Worksheet("Llamadas 911").Cell(35, 10).IsEmpty(), "CNIEDT no presenta nacional incompleto como completo");
}
var pdf = ExportacionesFese.Acuse(new CargaFese { IdCarga = Guid.NewGuid(), Entidad = "Entidad ficticia", Periodo = new(2026, 9, 1), Tipo = "INICIAL", Usuario = "Prueba", NombreArchivo = "formato-ficticio.xlsx", FechaCreacion = RepositorioFese.Ahora() }, [new("Centro ficticio",10101,12)], [], catalogo, false);
Assert(System.Text.Encoding.Latin1.GetString(pdf).StartsWith("%PDF-1.4"), "Genera acuse PDF");
Assert(System.Text.Encoding.Latin1.GetString(pdf).Contains("Comparativo contra el mes anterior"), "El comprobante sigue el formato mensual institucional");
var textoPrevio = System.Text.Encoding.Latin1.GetString(pdf);
Assert(textoPrevio.Contains("(PREVIO) Tj") && textoPrevio.Contains("0.81915 0.57358 -0.57358 0.81915"), "La vista previa lleva marca de agua diagonal como SIIID");
Assert(!textoPrevio.Contains("VISTA PREVIA -") && !textoPrevio.Contains("Este documento no acredita"), "El aviso previo no se inserta en el párrafo");
Assert(!textoPrevio.Contains("Folio:") && !textoPrevio.Contains("Usuario de carga:"), "El comprobante no muestra folio ni usuario");
var enero = new DateTime(2027, 1, 4);
Assert(PoliticaEntregaFese.Corte(enero) == new DateTime(2026, 12, 1), "El corte de enero corresponde a diciembre del año anterior");
PoliticaEntregaFese.Validar(new(2026, 12, 1), false, false, enero);
PoliticaEntregaFese.Validar(new(2026, 9, 1), true, true, enero);
Rechaza(() => PoliticaEntregaFese.Validar(new(2026, 11, 1), false, false, enero), "Una carga inicial no admite otro corte");
Rechaza(() => PoliticaEntregaFese.Validar(new(2026, 12, 1), false, true, enero), "Una entrega existente se envía por Actualizaciones");
Rechaza(() => PoliticaEntregaFese.Validar(new(2026, 9, 1), true, false, enero), "Una actualización necesita entrega aceptada");
Rechaza(() => PoliticaEntregaFese.Validar(new(2027, 1, 1), true, true, enero), "Las actualizaciones no admiten meses sin cerrar");
var categoriasAcuse = new[] { "MÉDICO", "PROTECCIÓN CIVIL", "SEGURIDAD", "SERVICIOS PÚBLICOS", "ASISTENCIA", "OTROS SERVICIOS", "IMPROCEDENTES" };
var catalogoAcuse = categoriasAcuse.Select((c, i) => new IncidenteFese { Codigo = (i + 1) * 10000, Categoria = c, Procedente = i < 6 }).ToList();
var filasAcuse = catalogoAcuse.Select((c, i) => new FilaFese("Centro de prueba", c.Codigo, 1000 + i * 100)).ToList();
var previasAcuse = catalogoAcuse.Select((c, i) => new DatoFese { Codigo = c.Codigo, Categoria = c.Categoria, Total = 2000 + i * 100 }).ToList();
var cargaAcuse = new CargaFese { IdCarga = Guid.NewGuid(), Entidad = "Entidad de prueba", Periodo = new(2026, 10, 1), Tipo = "INICIAL", Usuario = "prueba", FechaCreacion = new(2026, 11, 4, 10, 0, 0, TimeSpan.FromHours(-6)) };
var definitivo = ExportacionesFese.Acuse(cargaAcuse, filasAcuse, previasAcuse, catalogoAcuse, true, cargaAcuse.FechaCreacion);
Assert(System.Text.Encoding.Latin1.GetString(definitivo).Contains("certifica") && !System.Text.Encoding.Latin1.GetString(definitivo).Contains("(PREVIO) Tj"), "Solo el definitivo certifica la entrega");
Assert(System.Text.Encoding.Latin1.GetString(definitivo).Contains("0 0 1 rg"), "El comprobante resalta variaciones significativas en azul");
var conAdvertencias = ExportacionesFese.Acuse(cargaAcuse, filasAcuse, [], catalogoAcuse, false);
var textoConAdvertencias = System.Text.Encoding.Latin1.GetString(conAdvertencias);
Assert(!textoConAdvertencias.Contains("Observaciones:") && !textoConAdvertencias.Contains("Centro de prueba 1: revise"), "El acuse omite las advertencias de validación");
var formato = Environment.GetEnvironmentVariable("FESE_TEST_FORMATO");
var rutaCatalogo = Environment.GetEnvironmentVariable("FESE_TEST_CATALOGO");
if (formato is not null && rutaCatalogo is not null)
{
    var realCatalogo = System.Text.Json.JsonSerializer.Deserialize<List<IncidenteFese>>(File.ReadAllText(rutaCatalogo))!;
    var real = lector.Leer(File.ReadAllBytes(formato), realCatalogo, "Chiapas", new DateTime(2026,9,1));
    Assert(real.Errores.Count == 0 && real.Filas.Count == 2820, "Lee formato FESE de diez centros y 282 claves sin depender de hojas numeradas");
}
using (var diferencias = new XLWorkbook(new MemoryStream(ExportacionesFese.Diferencias([new("Centro anterior", 10101, 10)], [new("Centro nuevo", 10101, 20)]))))
{
    Assert(diferencias.Worksheet(1).LastRowUsed()!.RowNumber() == 3, "La exportación conserva altas y bajas de centros");
}
hoja.Cell(1, 2).Value = 2026;
var desconocida = libro.AddWorksheet("Centro sin encabezados");
desconocida.Cell(1,1).Value = "Datos no reconocidos";
Assert(lector.Leer(Guardar(libro), catalogo).Advertencias.Any(x => x.Contains("Centro sin encabezados")), "Advierte hojas que no fueron interpretadas");
// Regresión: una hoja FESE V.2.0 con D19 sobrescrita como cero no debe omitirse.
using (var libroEncabezado = new XLWorkbook())
{
    var normal = libroEncabezado.AddWorksheet("C01");
    var afectada = libroEncabezado.AddWorksheet("C08");
    void PrepararCentro(IXLWorksheet hojaCentro, string nombre, int cantidad)
    {
        hojaCentro.Cell("B18").Value = "Nombre del Centro:";
        hojaCentro.Cell("D18").Value = nombre;
        hojaCentro.Cell("B19").Value = "ID";
        hojaCentro.Cell("C19").Value = "Incidente";
        hojaCentro.Cell("D19").Value = "Cantidad";
        hojaCentro.Cell("B20").Value = 10101;
        hojaCentro.Cell("C20").Value = "Ejemplo";
        hojaCentro.Cell("D20").Value = cantidad;
    }

    PrepararCentro(normal, "Centro de prueba 1", 12);
    PrepararCentro(afectada, "Centro de prueba 2", 29);
    afectada.Cell("D19").Value = 0;
    var lectura = lector.Leer(Guardar(libroEncabezado), catalogo);
    Assert(lectura.Errores.Count == 0 && lectura.Filas.Count == 2 &&
        lectura.Filas.Single(x => x.Centro == "Centro de prueba 2").Total == 29 &&
        lectura.Advertencias.Any(x => x.Contains("C08") && x.Contains("D19")),
        "Lee las cantidades de una hoja FESE cuyo encabezado Cantidad se sobrescribió con 0");
    afectada.Cell("D19").Clear();
    lectura = lector.Leer(Guardar(libroEncabezado), catalogo);
    Assert(lectura.Errores.Count == 0 && lectura.Filas.Count == 2 &&
        lectura.Filas.Single(x => x.Centro == "Centro de prueba 2").Total == 29,
        "Lee la columna de cantidades del formato FESE si D19 está vacía");
    afectada.Cell("D19").Value = "Otra medida";
    lectura = lector.Leer(Guardar(libroEncabezado), catalogo);
    Assert(lectura.Errores.Any(x => x.Contains("C08") && x.Contains("Centro de prueba 2")),
        "Un centro declarado con estructura ambigua no puede omitirse de una entrega");
    afectada.Cell("D19").Value = "Cantidad";
    afectada.Cell("B20").Clear();
    lectura = lector.Leer(Guardar(libroEncabezado), catalogo);
    Assert(lectura.Errores.Any(x => x.Contains("C08") && x.Contains("Centro de prueba 2")),
        "Un centro declarado sin códigos legibles no se acepta como entrega parcial");
}
var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
{
    ["Modulos:FESE:Conexion"] = "FESE",
    ["ConnectionStrings:FESE"] = "Server=localhost;Initial Catalog=FESE_DEV;Integrated Security=true;TrustServerCertificate=true"
}).Build();
using (var dev = new DbFactory(config, new EntornoPrueba("Development")).Modulo("FESE"))
    Assert(dev.Database == "FESE_DEV", "Desarrollo selecciona FESE_DEV");
try { using var incorrecta = new DbFactory(config, new EntornoPrueba("Production")).Modulo("FESE"); throw new Exception("Producción aceptó base DEV"); }
catch (InvalidOperationException) { Console.WriteLine("OK: Producción rechaza una conexión a FESE_DEV"); }
Assert(PasswordFese.DebeCambiar(false, true), "Producción exige cambio cuando la cuenta está marcada");
Assert(!PasswordFese.DebeCambiar(true, true), "Desarrollo omite el cambio obligatorio aunque exista marca");
Assert(!PasswordFese.DebeCambiar(false, false), "No se obliga a cambiar a cuentas sin marca");
var hashInicialFese = "$2a$12$Mi2bNvZuKFkh/J8.GbmsP.THgHfMgAdXIujZiQ7rJJkBVy5lfAdk.";
Assert(BCrypt.Net.BCrypt.Verify("password01", hashInicialFese), "El hash del query autentica con password01");
var reglasPassword = new IngestaDeDatos.Api.Configuration.ReglasDdcpOptions { PasswordMinimo = 10, PasswordMaximoBytes = 72 };
Assert(PasswordFese.ValidarNueva("password01", hashInicialFese, reglasPassword) is not null, "No permite conservar la contrasena inicial al cambiarla");
Assert(PasswordFese.ValidarNueva("NuevaClave2026!", hashInicialFese, reglasPassword) is null, "Acepta una nueva contrasena distinta que cumple las reglas");
Assert(PasswordFese.ValidarNueva("corta", hashInicialFese, reglasPassword) is not null, "El cambio respeta las reglas de longitud");
// Una equivalencia expresa de centro no puede duplicar incidentes al validar.
var nombreVigente = "San Francisco del Rincon";
var aliasLargo = "San Francisco del Rincon - Purísima del Rincón";
var equivalencias = new Dictionary<string, string>
{
    [LectorFese.Normalizar(aliasLargo)] = nombreVigente,
    [LectorFese.Normalizar(nombreVigente)] = nombreVigente
};
using (var alias = new XLWorkbook())
{
    var h = alias.AddWorksheet("Centro");
    h.Cell(1, 1).Value = "Centro"; h.Cell(1, 2).Value = "Código"; h.Cell(1, 3).Value = "Cantidad";
    h.Cell(2, 1).Value = "San Francisco del Rincón - Purisima del Rincon"; h.Cell(2, 2).Value = 10101; h.Cell(2, 3).Value = 12;
    var cargaAlias = lector.Leer(Guardar(alias), catalogo, centros: equivalencias);
    Assert(cargaAlias.Errores.Count == 0 && cargaAlias.Filas.Single().Centro == nombreVigente, "Resuelve el nombre largo al nombre corto canónico");
    h.Cell(3, 1).Value = nombreVigente; h.Cell(3, 2).Value = 10101; h.Cell(3, 3).Value = 99;
    Assert(lector.Leer(Guardar(alias), catalogo, centros: equivalencias).Errores.Count > 0, "Rechaza dos aliases con el mismo código");
    h.Cell(2, 1).Value = "C4-Obregón"; h.Cell(3, 1).Value = "c4  obregon";
    Assert(lector.Leer(Guardar(alias), catalogo).Errores.Count > 0, "Rechaza duplicados por espacios, signos, acentos y mayúsculas");
}
using (var formatoCniedt = new XLWorkbook())
{
    var h = formatoCniedt.AddWorksheet("Llamadas 911");
    h.Cell("A1").Value = "Llamadas procedentes 911 2026";
    h.Cell("J2").Value = "septiembre";
    for (var i = 1; i <= 32; i++)
    {
        h.Cell(i + 2, 1).Value = "Entidad " + i;
        h.Cell(i + 2, 10).Value = 999;
        h.Cell(i + 2, 9).Value = 77;
    }
    h.Cell("A35").Value = "Total";
    h.Cell("J35").FormulaA1 = "SUM(J3:J34)";
    formatoCniedt.AddWorksheet("Otra hoja").Cell("A1").Value = 123;
    var bytesPlantilla = Guardar(formatoCniedt);
    foreach (var completo in new[] { false, true })
    {
        using var memoria = new MemoryStream();
        memoria.Write(bytesPlantilla); memoria.Position = 0;
        using (var documento = SpreadsheetDocument.Open(memoria, true))
        {
            var resumen = completo ? Enumerable.Range(1, 32).Select(i => new TotalCniedt(i, 9, 10)).ToList() : totales;
            Assert(PlantillaCniedtFese.LeerAnio(documento) == 2026, "Lee el año de la plantilla");
            PlantillaCniedtFese.Llenar(documento, resumen, entidades, new DateTime(2026, 9, 1));
        }
        memoria.Position = 0;
        using var salida = new XLWorkbook(memoria);
        var hojaSalida = salida.Worksheet("Llamadas 911");
        Assert(hojaSalida.Cell("J3").GetValue<long>() == (completo ? 10 : 12), "CNIEDT escribe el total de la entidad");
        Assert(completo ? hojaSalida.Cell("J4").GetValue<long>() == 10 : hojaSalida.Cell("J4").IsEmpty(), "CNIEDT elimina cifras anteriores de entidades sin entrega");
        Assert(completo ? hojaSalida.Cell("J35").GetValue<long>() == 320 : hojaSalida.Cell("J35").IsEmpty(), "CNIEDT guarda el nacional exacto o lo deja vacío");
        Assert(!hojaSalida.Cell("J35").HasFormula && hojaSalida.Cell("I3").GetValue<long>() == 77 && salida.Worksheet("Otra hoja").Cell("A1").GetValue<long>() == 123, "CNIEDT no conserva un nacional desactualizado ni modifica otros meses u hojas");
    }
}
var (archivoAnual, filasAnuales) = await InformeAnualFese.Generar(FilasInformePrueba(), CancellationToken.None);
using (var anual = new XLWorkbook(new MemoryStream(archivoAnual)))
{
    var h = anual.Worksheet(1);
    Assert(filasAnuales == 1 && h.Cell("F2").GetString() == nombreVigente && h.Cell("R2").GetValue<long>() == 11636 && h.Cell("S2").GetValue<long>() == 11862, "Excel anual conserva la clave y las cantidades de octubre y noviembre");
}
Console.WriteLine("Pruebas correctas");

static async IAsyncEnumerable<FilaAnualFese> FilasInformePrueba()
{
    await Task.CompletedTask;
    yield return new(2026, "10101", "Procedentes", "OCCIDENTE", "GUANAJUATO", "San Francisco del Rincon", "MÉDICO", "Ejemplo",
        0, 0, 0, 0, 0, 0, 0, 0, 0, 11636, 11862, 0);
}

static void Rechaza(Action accion, string mensaje)
{
    try { accion(); }
    catch (ArgumentException) { Console.WriteLine("OK: " + mensaje); return; }
    throw new Exception(mensaje);
}

static void Assert(bool valor, string mensaje)
{
    if (!valor) throw new Exception(mensaje);
    Console.WriteLine("OK: " + mensaje);
}

static byte[] Guardar(XLWorkbook libro)
{
    var nuevo = new MemoryStream();
    libro.SaveAs(nuevo);
    return nuevo.ToArray();
}

sealed class EntornoPrueba(string ambiente) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = ambiente;
    public string ApplicationName { get; set; } = "Prueba";
    public string ContentRootPath { get; set; } = ".";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
