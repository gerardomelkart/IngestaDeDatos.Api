using System.IO.Compression;
using System.Text;
using Dapper;
using IngestaDeDatos.Api.Configuration;
using IngestaDeDatos.Api.Data;
using IngestaDeDatos.Api.Models;
using IngestaDeDatos.Api.Services;
using IngestaDeDatos.Api.Validators;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using System.Data;
using System.Text.Json;

namespace IngestaDeDatos.Api.Fese;

public sealed class ErrorFeseAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        var error = context.Exception;
        if (error is OperationCanceledException && context.HttpContext.RequestAborted.IsCancellationRequested) return;
        var status = error is UnauthorizedAccessException ? 403 : error is ArgumentException ? 400 : error is SqlException sql && sql.Number is >= 51000 and <= 51999 ? 409 : 500;
        var mensaje = status == 500 ? "No se pudo completar la operación FESE. Consulte el registro del servicio." : error.Message;
        if (status == 500)
            context.HttpContext.RequestServices.GetRequiredService<ILogger<ErrorFeseAttribute>>()
                .LogError("Error FESE {Tipo}; solicitud {Solicitud}; número SQL {NumeroSql}.",
                    error.GetType().Name, context.HttpContext.TraceIdentifier, (error as SqlException)?.Number);
        context.Result = new ObjectResult(new { mensaje }) { StatusCode = status };
        context.ExceptionHandled = true;
    }
}

[ApiController, Authorize, Route("api/fese"), ErrorFese, ServiceFilter(typeof(PasswordFeseFilter))]
public sealed class FeseController(AccesoFese acceso, RepositorioFese repo, PermisosFese permisos, PasswordFese password, DbFactory factory, LectorFese lector, UsuariosService usuarios, IOptions<ReglasDdcpOptions> reglas) : ControllerBase
{
    private static readonly SemaphoreSlim InformesPesados = new(1, 1);
    private const string MimeExcel = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private static void Anio(int anio)
    {
        if (anio is < 2000 or > 2100) throw new ArgumentException("El año debe estar entre 2000 y 2100.");
    }
    private async Task<CargaFese> Autorizada(Guid id, bool cargar = false)
    {
        var usuario = await acceso.Actual(User, cargar);
        var carga = await repo.Carga(id);
        AccesoFese.Entidad(usuario, carga.IdEntidad);
        return carga;
    }
    [HttpGet("catalogos")]
    public async Task<IActionResult> Catalogos()
    {
        var usuario = await acceso.Actual(User);
        await using var db = factory.Auth();
        var roles = await db.QueryAsync("SELECT CLAVE clave, NOMBRE nombre, NACIONAL_OBLIGATORIO nacionalObligatorio, PUEDE_CARGAR puedeCargar FROM dbo.CAT_ROL WHERE HABILITADO = 1 ORDER BY ORDEN");
        var meses = await db.QueryAsync("SELECT ID_MES id, NOMBRE nombre FROM dbo.CAT_MES ORDER BY ID_MES");
        var hoy = RepositorioFese.Ahora().Date;
        await using var dbFese = factory.Modulo("FESE");
        var anios = await dbFese.QueryAsync<int>("""
            SELECT DISTINCT YEAR(PERIODO) FROM dbo.FESE_CARGA
            WHERE (@entidad IS NULL OR ID_ENTIDAD = @entidad)
            """, new { entidad = usuario.EsNacional ? (int?)null : usuario.IdEntidad });
        var aniosDisponibles = anios.Append(hoy.Year).Distinct().OrderByDescending(anio => anio);
        var corte = PoliticaEntregaFese.Corte(hoy);
        return Ok(new { requiereCambioPassword = await password.Requiere(usuario.IdUsuario), passwordMinimo = reglas.Value.PasswordMinimo, permisos = await permisos.Efectivos(usuario), corte = new { anio = corte.Year, mes = corte.Month }, usuario, entidades = (await repo.Entidades()).Where(e => usuario.EsNacional || e.IdEntidad == usuario.IdEntidad), incidentes = await repo.Catalogo(), roles, meses, anios = aniosDisponibles });
    }
    public sealed record CambioPassword(string? Actual, string? Nueva);
    [HttpPost("password")]
    public async Task<IActionResult> CambiarPassword(CambioPassword request)
    {
        var usuario = await acceso.Actual(User);
        var error = await password.Cambiar(usuario.IdUsuario, request.Actual ?? "", request.Nueva ?? "");
        return error is null ? Ok(new { mensaje = "Contraseña actualizada correctamente." }) : BadRequest(new { mensaje = error });
    }
    [HttpPost("cargas/validar")]
    public async Task<IActionResult> Validar([FromForm] IFormFile archivo, [FromForm] int idEntidad, [FromForm] int anio, [FromForm] int mes, [FromForm] bool actualizacion = false)
    {
        var usuario = await acceso.Actual(User, true);
        var permiso = await permisos.Efectivos(usuario);
        if (!(actualizacion ? permiso.HabilitaActualizacion : permiso.HabilitaCarga))
            return StatusCode(403, new { mensaje = actualizacion ? "Las actualizaciones están desactivadas para su cuenta." : "La carga inicial está desactivada para su cuenta." });
        var entidad = AccesoFese.Entidad(usuario, idEntidad);
        Anio(anio);
        if (mes is < 1 or > 12) throw new ArgumentException("Seleccione un mes válido.");
        var periodo = new DateTime(anio, mes, 1);
        if (periodo > PoliticaEntregaFese.Corte(RepositorioFese.Ahora().Date)) throw new ArgumentException("No se permite reportar periodos futuros.");
        if (!actualizacion) PoliticaEntregaFese.Validar(periodo, false, false, RepositorioFese.Ahora().Date);
        if (archivo.Length <= 0 || archivo.Length > reglas.Value.MaxArchivoBytes) throw new ArgumentException("Archivo vacío o demasiado grande.");
        if (Path.GetExtension(archivo.FileName).ToLowerInvariant() is not (".xlsx" or ".xlsm"))
            throw new ArgumentException("Seleccione un archivo .xlsx o .xlsm. Para .xls, guarde una copia como .xlsx.");
        using var stream = new MemoryStream();
        await archivo.CopyToAsync(stream);
        var bytes = stream.ToArray();
        var catalogo = await repo.Catalogo();
        var entidadNombre = (await repo.Entidades()).SingleOrDefault(e => e.IdEntidad == entidad)?.Nombre
            ?? throw new ArgumentException("La entidad está deshabilitada.");
        var centros = await repo.Centros(entidad);
        LecturaFese lectura;
        try { lectura = lector.Leer(bytes, catalogo, entidadNombre, periodo,
            permitirAnioDistinto: !actualizacion && usuario.EsNacional && usuario.PuedeAdministrarUsuarios, centros: centros); }
        catch (Exception ex) when (ex is not SqlException)
        {
            throw new ArgumentException("No fue posible leer el libro de Excel. Revise que sea válido y no esté protegido.");
        }
        if (lectura.Errores.Count > 0) return BadRequest(new { mensaje = "Revise la información del archivo.", errores = lectura.Errores, advertencias = lectura.Advertencias });
        await repo.AdvertirHistorico(entidad, periodo, lectura, centros);
        var actuales = await repo.Datos(anio, entidad, mes);
        var recibidos = lectura.Filas.Select(x => LectorFese.ClaveCentro(x.Centro, centros)).ToHashSet();
        foreach (var centro in actuales.Select(x => x.Centro).Distinct().Where(x => !recibidos.Contains(LectorFese.ClaveCentro(x, centros))))
            lectura.Advertencias.Add($"La actualización eliminará el centro {centro} del periodo porque no está en el archivo nuevo. Revise las diferencias antes de aceptar.");
        var nombre = Path.GetFileName(archivo.FileName.Replace('\\', '/'));
        if (nombre.Length > 255) throw new ArgumentException("El nombre del archivo es demasiado largo.");
        var id = await repo.Guardar(entidad, periodo, usuario.IdUsuario, usuario.Usuario, nombre, bytes, lectura, actualizacion);
        if (!id.HasValue)
            return Conflict(new { mensaje = "Este periodo ya tiene una entrega aceptada. Utilice Actualizaciones para sustituirla.", codigo = "ENTREGA_YA_ACEPTADA" });
        return Ok(new { idCarga = id.Value, advertencias = lectura.Advertencias, filas = lectura.Filas.Count, total = lectura.Filas.Sum(x => x.Total) });
    }
    [HttpGet("cargas")]
    public async Task<IActionResult> Cargas(int anio, int? idEntidad, int? mes = null)
    {
        Anio(anio);
        if (mes is < 1 or > 12) throw new ArgumentException("El mes debe estar entre 1 y 12.");
        var u = await acceso.Actual(User);
        var entidad = u.EsNacional && idEntidad is null ? (int?)null : AccesoFese.Entidad(u, idEntidad);
        return Ok(await repo.Cargas(anio, entidad, mes));
    }
    [HttpGet("cargas/{id:guid}")]
    public async Task<IActionResult> Detalle(Guid id)
    {
        var c = await Autorizada(id);
        var filas = await repo.Filas(c);
        var baseFilas = c.IdCargaBase.HasValue ? await repo.Filas(await repo.Carga(c.IdCargaBase.Value)) : [];
        var centros = await repo.Centros(c.IdEntidad);
        var antiguos = baseFilas.ToDictionary(x => (LectorFese.ClaveCentro(x.Centro, centros), x.Codigo));
        var nuevos = filas.ToDictionary(x => (LectorFese.ClaveCentro(x.Centro, centros), x.Codigo));
        var diferencias = antiguos.Keys.Union(nuevos.Keys).Select(k => new DiferenciaFese(
            nuevos.GetValueOrDefault(k)?.Centro ?? antiguos[k].Centro, k.Codigo,
            antiguos.TryGetValue(k, out var a) ? a.Total : null,
            nuevos.TryGetValue(k, out var n) ? n.Total : null)).Where(x => x.Anterior != x.Nuevo).ToList();
        return Ok(new { carga = c, advertencias = await repo.Advertencias(id), total = filas.Sum(x => x.Total), centros = filas.Select(x => LectorFese.ClaveCentro(x.Centro, centros)).Distinct().Count(), diferencias });
    }
    [HttpGet("cargas/{id:guid}/diferencias")]
    public async Task<IActionResult> Diferencias(Guid id)
    {
        var c = await Autorizada(id);
        var filas = await repo.Filas(c);
        var anteriores = c.IdCargaBase.HasValue ? await repo.Filas(await repo.Carga(c.IdCargaBase.Value)) : [];
        return File(ExportacionesFese.Diferencias(anteriores, filas, await repo.Centros(c.IdEntidad)), MimeExcel, $"FESE-diferencias-{id}.xlsx");
    }
    [HttpGet("cargas/{id:guid}/acuse")]
    public async Task<IActionResult> Acuse(Guid id)
    {
        await Autorizada(id);
        var (c, filas) = await repo.DatosAcuse(id);
        var entidad = System.Text.RegularExpressions.Regex.Replace(c.Entidad, "[<>:\"/\\\\|?*]", "-").Trim();
        var nombre = $"Acuse FESE - {ExportacionesFese.Mes(c.Periodo.Month)} {c.Periodo.Year} - {entidad}.pdf";
        if (c.Estado is not ("PENDIENTE" or "ACEPTADA" or "SUSTITUIDA"))
            throw new ArgumentException("La carga fue cancelada.");
        if (filas.Count == 0)
            throw new ArgumentException("No hay datos conservados para generar este acuse.");
        var comparativo = await repo.Comparativo(id);
        if (comparativo.Count == 0 && !await repo.TieneComparativoCapturado(id))
        {
            var anterior = c.Periodo.AddMonths(-1);
            comparativo = await repo.Datos(anterior.Year, c.IdEntidad, anterior.Month);
        }
        var definitivo = c.Estado is "ACEPTADA" or "SUSTITUIDA";
        var fecha = c.FechaAceptacion ?? c.FechaCreacion;
        var pdf = ExportacionesFese.Acuse(c, filas, comparativo, await repo.Catalogo(incluirInactivos: true), definitivo, fecha);
        return File(pdf, "application/pdf", nombre);
    }
    [HttpPost("cargas/{id:guid}/aceptar")]
    public async Task<IActionResult> Aceptar(Guid id)
    {
        var c = await Autorizada(id, true);
        var usuario = await acceso.Actual(User, true);
        if (c.Estado == "ACEPTADA") return Ok(new { mensaje = "La entrega ya está aceptada." });
        if (c.Estado != "PENDIENTE") throw new ArgumentException("La carga ya no está pendiente.");
        PoliticaEntregaFese.Validar(c.Periodo, c.Tipo == "ACTUALIZACION", c.IdCargaBase.HasValue, RepositorioFese.Ahora().Date);
        var permiso = await permisos.Efectivos(usuario);
        if (!(c.Tipo == "ACTUALIZACION" ? permiso.HabilitaActualizacion : permiso.HabilitaCarga))
            return StatusCode(403, new { mensaje = "La operación está desactivada. Su carga permanece pendiente; podrá aceptarla al habilitarla nuevamente." });
        await repo.Confirmar(id, usuario.IdUsuario);
        return Ok(new { mensaje = "Entrega aceptada correctamente." });
    }
    [HttpPost("cargas/{id:guid}/cancelar")]
    public async Task<IActionResult> Cancelar(Guid id)
    {
        await Autorizada(id, true);
        var u = await acceso.Actual(User, true);
        await repo.Cancelar(id, u.IdUsuario);
        return Ok(new { mensaje = "Carga cancelada; la información vigente se conserva." });
    }
    [HttpGet("cargas/{id:guid}/original")]
    public async Task<IActionResult> Original(Guid id)
    {
        var c = await Autorizada(id);
        var filas = await repo.Filas(c);
        var catalogo = await repo.Catalogo(incluirInactivos: true);
        if (filas.Count == 0 && c.Estado == "CANCELADA")
        {
            var archivo = await repo.ArchivoCanceladoLegado(id);
            var recuperada = lector.Leer(archivo, catalogo, c.Entidad, c.Periodo, permitirAnioDistinto: c.Tipo == "INICIAL");
            if (recuperada.Errores.Count > 0 || recuperada.Filas.Count == 0)
                throw new ArgumentException("No fue posible recuperar las filas de la carga cancelada.");
            await repo.RecuperarCancelada(id, recuperada.Filas);
            filas = recuperada.Filas;
        }
        if (filas.Count == 0) throw new ArgumentException("No hay filas conservadas para generar el Excel.");

        var incidentes = catalogo.ToDictionary(i => i.Codigo);
        var datos = filas.OrderBy(f => f.Centro).ThenBy(f => f.Codigo).Select(f =>
        {
            var incidente = incidentes.GetValueOrDefault(f.Codigo);
            return new DatoFese
            {
                IdEntidad = c.IdEntidad,
                Entidad = c.Entidad,
                Periodo = c.Periodo,
                Centro = f.Centro,
                Codigo = f.Codigo,
                Incidente = incidente?.Nombre ?? "",
                Categoria = incidente?.Categoria ?? "",
                Procedente = incidente?.Procedente ?? false,
                Total = f.Total
            };
        });
        return File(ExportacionesFese.Excel(datos, anual: false), MimeExcel, Path.ChangeExtension(c.NombreArchivo, ".xlsx"));
    }
    [HttpGet("exportar")]
    public async Task<IActionResult> Exportar(int anio, int? idEntidad, int? mes, string? categoria, int? codigo, bool anual = false, CancellationToken ct = default)
    {
        Anio(anio);
        if (mes.HasValue && mes is < 1 or > 12) throw new ArgumentException("Mes inválido.");
        var u = await acceso.Actual(User);
        var entidad = u.EsNacional && idEntidad is null ? (int?)null : AccesoFese.Entidad(u, idEntidad);
        if (!await InformesPesados.WaitAsync(0, ct))
            return StatusCode(429, new { mensaje = "Ya se está generando otro informe nacional. Intente nuevamente cuando termine." });
        try
        {
            var datos = (await repo.DatosInforme(anio, entidad, mes)).Where(x => (string.IsNullOrEmpty(categoria) || x.Categoria == categoria) && (!codigo.HasValue || x.Codigo == codigo));
            return File(ExportacionesFese.Excel(datos, anual), MimeExcel, $"FESE-{anio}-{(anual ? "anual" : "consulta")}.xlsx");
        }
        finally { InformesPesados.Release(); }
    }
    private static DateTime MesInforme(string? texto)
    {
        if (!DateTime.TryParseExact(texto + "-01", "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var fecha)
            || fecha.Year is < 2000 or > 2100)
            throw new ArgumentException("Seleccione un mes válido.");
        return fecha;
    }

    private Task<List<byte[]>> BloquesRds(DateTime inicio, DateTime fin, CancellationToken ct, int[]? anios = null)
        => ConsultarBloquesInforme("""
            SET NOCOUNT ON;
            SELECT v.codigo Codigo, v.procedencia Procedencia, v.region Region, v.estado Estado,
                   v.centro Centro, v.tipo Tipo, v.incidente Incidente, v.total Total,
                   DATEFROMPARTS(v.ao, v.mes, 1) Periodo, v.mes_largo MesLargo, v.fecha FechaOriginal
            INTO #FilasInforme
            FROM dbo.FESE_VW_EXTRACTO_RDS v
            WHERE v.ao BETWEEN YEAR(@inicio) AND YEAR(DATEADD(day, -1, @fin))
                AND (@todos = 1 OR v.ao IN @anios)
                AND (v.ao > YEAR(@inicio) OR v.mes >= MONTH(@inicio))
                AND (v.ao < YEAR(@fin) OR v.mes < MONTH(@fin))
            OPTION (RECOMPILE);

            CREATE CLUSTERED INDEX IX_FilasInforme_Periodo ON #FilasInforme(Periodo);

            -- Un bloque gzip por mes evita enviar cada fila por separado.
            SELECT COMPRESS((
                SELECT f.Codigo, f.Procedencia, f.Region, f.Estado, f.Centro, f.Tipo,
                       f.Incidente, f.Total, f.Periodo, f.MesLargo, f.FechaOriginal
                FROM #FilasInforme f
                WHERE f.Periodo = m.Periodo
                FOR JSON PATH
            ))
            FROM (SELECT DISTINCT Periodo FROM #FilasInforme) m
            ORDER BY m.Periodo;
            """, inicio, fin, ct, anios);

    private Task<List<byte[]>> BloquesAnuales(DateTime inicio, DateTime fin, CancellationToken ct, int[]? anios)
        => ConsultarBloquesInforme("""
            SET NOCOUNT ON;
            -- La vista ya unifica las etiquetas. Reducir a una fila anual por clave
            -- antes de transferir el resultado a la API, incluidos los totales cero.
            SELECT v.ao Anio, v.codigo Codigo, MIN(v.procedencia) Procedencia,
                   MIN(v.region) Region, UPPER(v.estado COLLATE Latin1_General_100_BIN2) Estado,
                   v.centro COLLATE Latin1_General_100_BIN2 Centro, MIN(v.tipo) Tipo, MIN(v.incidente) Incidente,
                   SUM(CASE WHEN v.mes = 1 THEN CONVERT(bigint, v.total) ELSE CONVERT(bigint, 0) END) Enero,
                   SUM(CASE WHEN v.mes = 2 THEN CONVERT(bigint, v.total) ELSE CONVERT(bigint, 0) END) Febrero,
                   SUM(CASE WHEN v.mes = 3 THEN CONVERT(bigint, v.total) ELSE CONVERT(bigint, 0) END) Marzo,
                   SUM(CASE WHEN v.mes = 4 THEN CONVERT(bigint, v.total) ELSE CONVERT(bigint, 0) END) Abril,
                   SUM(CASE WHEN v.mes = 5 THEN CONVERT(bigint, v.total) ELSE CONVERT(bigint, 0) END) Mayo,
                   SUM(CASE WHEN v.mes = 6 THEN CONVERT(bigint, v.total) ELSE CONVERT(bigint, 0) END) Junio,
                   SUM(CASE WHEN v.mes = 7 THEN CONVERT(bigint, v.total) ELSE CONVERT(bigint, 0) END) Julio,
                   SUM(CASE WHEN v.mes = 8 THEN CONVERT(bigint, v.total) ELSE CONVERT(bigint, 0) END) Agosto,
                   SUM(CASE WHEN v.mes = 9 THEN CONVERT(bigint, v.total) ELSE CONVERT(bigint, 0) END) Septiembre,
                   SUM(CASE WHEN v.mes = 10 THEN CONVERT(bigint, v.total) ELSE CONVERT(bigint, 0) END) Octubre,
                   SUM(CASE WHEN v.mes = 11 THEN CONVERT(bigint, v.total) ELSE CONVERT(bigint, 0) END) Noviembre,
                   SUM(CASE WHEN v.mes = 12 THEN CONVERT(bigint, v.total) ELSE CONVERT(bigint, 0) END) Diciembre
            INTO #FilasAnuales
            FROM dbo.FESE_VW_EXTRACTO_RDS v
            WHERE v.ao BETWEEN YEAR(@inicio) AND YEAR(DATEADD(day, -1, @fin))
                AND (@todos = 1 OR v.ao IN @anios)
                AND (v.ao > YEAR(@inicio) OR v.mes >= MONTH(@inicio))
                AND (v.ao < YEAR(@fin) OR v.mes < MONTH(@fin))
            GROUP BY v.ao, v.codigo, v.estado COLLATE Latin1_General_100_BIN2, v.centro COLLATE Latin1_General_100_BIN2
            OPTION (RECOMPILE);

            CREATE CLUSTERED INDEX IX_FilasAnuales_Anio ON #FilasAnuales(Anio);

            SELECT COMPRESS((
                SELECT f.*
                FROM #FilasAnuales f
                WHERE f.Anio = a.Anio
                ORDER BY f.Codigo, f.Estado, f.Centro
                FOR JSON PATH
            ))
            FROM (SELECT DISTINCT Anio FROM #FilasAnuales) a
            ORDER BY a.Anio;
            """, inicio, fin, ct, anios);

    private async Task<List<byte[]>> ConsultarBloquesInforme(string sql, DateTime inicio, DateTime fin,
        CancellationToken ct, int[]? anios)
    {
        await using var db = factory.Modulo("FESE");
        var bloques = await db.QueryAsync<byte[]>(new CommandDefinition(sql,
            new { inicio, fin, todos = anios is null, anios = anios ?? Array.Empty<int>() },
            commandTimeout: 180, cancellationToken: ct));
        return bloques.ToList();
    }

    private static async IAsyncEnumerable<T> DescomprimirInforme<T>(IEnumerable<byte[]> bloques,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var bloque in bloques)
        {
            ct.ThrowIfCancellationRequested();
            using var comprimido = new MemoryStream(bloque);
            using var gzip = new GZipStream(comprimido, CompressionMode.Decompress);
            using var json = Encoding.CreateTranscodingStream(gzip, Encoding.Unicode, Encoding.UTF8);
            await foreach (var fila in JsonSerializer.DeserializeAsyncEnumerable<T>(json, cancellationToken: ct))
            {
                if (fila is null) throw new InvalidOperationException("SQL devolvió una fila de informe vacía.");
                yield return fila;
            }
        }
    }

    private static int[] ValidarAniosInforme(int[] anios)
    {
        foreach (var anio in anios) Anio(anio);
        return anios.Distinct().Order().ToArray();
    }

    [HttpGet("extracto-rds")]
    public async Task<IActionResult> ExtractoRds(string? desde, string? hasta, [FromQuery] int[] anios, CancellationToken ct)
    {
        if (!(await acceso.Actual(User)).EsNacional)
            throw new UnauthorizedAccessException("El extracto requiere alcance nacional.");
        if (!await InformesPesados.WaitAsync(0, ct))
            return StatusCode(429, new { mensaje = "Ya se está generando otro informe nacional. Intente nuevamente cuando termine." });
        try
        {
            var seleccion = anios.Length > 0 ? ValidarAniosInforme(anios) : null;
            var inicio = seleccion is null ? MesInforme(desde) : new DateTime(seleccion[0], 1, 1);
            var corte = seleccion is null ? MesInforme(hasta) : new DateTime(seleccion[^1], 12, 1);
            if (inicio > corte) throw new ArgumentException("El mes inicial debe ser anterior o igual al final.");
            var ejecutable = ExtractoRdsFese.BuscarEjecutable();
            if (ejecutable is null)
                return StatusCode(503, new { mensaje = "Rscript no está disponible en el servidor. Configure FESE_RSCRIPT con la ruta completa del ejecutable." });
            var logger = HttpContext.RequestServices.GetRequiredService<ILogger<FeseController>>();
            var reloj = System.Diagnostics.Stopwatch.StartNew();
            var bloques = await BloquesRds(inicio, corte.AddMonths(1), ct, seleccion);
            logger.LogInformation("Extracto RDS {Solicitud}: SQL terminó en {Milisegundos} ms con {Bloques} meses.",
                HttpContext.TraceIdentifier, reloj.ElapsedMilliseconds, bloques.Count);
            if (bloques.Count == 0) return NotFound(new { mensaje = "El rango no tiene datos." });
            reloj.Restart();
            var (archivo, filas) = await ExtractoRdsFese.Generar(DescomprimirInforme<FilaRdsFese>(bloques, ct), ejecutable, ct);
            logger.LogInformation("Extracto RDS {Solicitud}: generación terminó en {Milisegundos} ms con {Filas} filas y {Bytes} bytes.",
                HttpContext.TraceIdentifier, reloj.ElapsedMilliseconds, filas, archivo.Length);
            return File(archivo, "application/octet-stream", $"fese-{inicio:yyyy-MM}-{corte:yyyy-MM}.rds");
        }
        finally { InformesPesados.Release(); }
    }

    [HttpGet("rep-anual")]
    public async Task<IActionResult> RepAnual(string? hasta, [FromQuery] int[] anios, CancellationToken ct)
    {
        if (!(await acceso.Actual(User)).EsNacional)
            throw new UnauthorizedAccessException("El reporte requiere alcance nacional.");
        if (!await InformesPesados.WaitAsync(0, ct))
            return StatusCode(429, new { mensaje = "Ya se está generando otro informe nacional. Intente nuevamente cuando termine." });
        try
        {
            var seleccion = anios.Length > 0 ? ValidarAniosInforme(anios) : null;
            var corte = seleccion is null ? MesInforme(hasta) : new DateTime(seleccion[^1], 12, 1);
            var logger = HttpContext.RequestServices.GetRequiredService<ILogger<FeseController>>();
            var reloj = System.Diagnostics.Stopwatch.StartNew();
            var bloques = await BloquesAnuales(new DateTime(seleccion?[0] ?? 2000, 1, 1), corte.AddMonths(1), ct, seleccion);
            logger.LogInformation("Reporte anual {Solicitud}: SQL terminó en {Milisegundos} ms con {Bloques} años.",
                HttpContext.TraceIdentifier, reloj.ElapsedMilliseconds, bloques.Count);
            if (bloques.Count == 0) return NotFound(new { mensaje = "El corte no tiene datos." });
            reloj.Restart();
            var (archivo, filas) = await InformeAnualFese.Generar(DescomprimirInforme<FilaAnualFese>(bloques, ct), ct);
            logger.LogInformation("Reporte anual {Solicitud}: generación terminó en {Milisegundos} ms con {Filas} filas y {Bytes} bytes.",
                HttpContext.TraceIdentifier, reloj.ElapsedMilliseconds, filas, archivo.Length);
            return File(archivo, MimeExcel, $"Rep_anual{corte:yyyy-MM}.xlsx");
        }
        finally { InformesPesados.Release(); }
    }

    [HttpGet("cniedt")]
    public async Task<IActionResult> Cniedt(int anio)
    {
        Anio(anio);
        if (!(await acceso.Actual(User)).EsNacional)
            throw new UnauthorizedAccessException("El formato nacional requiere alcance nacional.");
        var nacional = await repo.Nacional(anio);
        return File(ExportacionesFese.Cniedt(nacional.Totales, nacional.Entidades, anio),
            MimeExcel, $"Formato-CNIEDT-{anio}.xlsx");
    }

    [HttpPost("cniedt")]
    [RequestSizeLimit(16 * 1024 * 1024)]
    public async Task<IActionResult> Cniedt([FromForm] IFormFile plantilla, [FromForm] int mes)
    {
        if (!(await acceso.Actual(User)).EsNacional)
            throw new UnauthorizedAccessException("El formato nacional requiere alcance nacional.");
        if (mes is < 1 or > 12) throw new ArgumentException("Seleccione un mes válido.");
        if (plantilla.Length == 0 || !string.Equals(Path.GetExtension(plantilla.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Seleccione una plantilla .xlsx.");
        using var entrada = new MemoryStream();
        await plantilla.CopyToAsync(entrada, HttpContext.RequestAborted);
        entrada.Position = 0;
        int anio;
        try
        {
            using var documento = DocumentFormat.OpenXml.Packaging.SpreadsheetDocument.Open(entrada, true);
            anio = PlantillaCniedtFese.LeerAnio(documento);
            Anio(anio);
            var periodo = new DateTime(anio, mes, 1);
            var nacional = await repo.Nacional(anio, mes);
            PlantillaCniedtFese.Llenar(documento, nacional.Totales, nacional.Entidades, periodo);
        }
        catch (Exception ex) when (ex is DocumentFormat.OpenXml.Packaging.OpenXmlPackageException
            or IOException or System.Xml.XmlException)
        {
            throw new ArgumentException("No se pudo abrir la plantilla CNIEDT.", ex);
        }
        return File(entrada.ToArray(), MimeExcel, $"Formato CNIEDT {anio}-{mes:00}.xlsx");
    }

    [HttpGet("usuarios")]
    public async Task<IActionResult> Usuarios()
    {
        await acceso.Actual(User, administra: true);
        await using var db = factory.Auth();
        var cuentas = (await db.QueryAsync<CuentaFese>("""
            SELECT u.ID_USUARIO idUsuario, u.USUARIO usuario, u.NOMBRE nombre, u.ROL rol,
                u.ES_NACIONAL esNacional, u.ID_ENTIDAD idEntidad, u.HABILITADO habilitado,
                CAST(CASE WHEN EXISTS(SELECT 1 FROM dbo.ING_USUARIO_MODULO m WHERE m.ID_USUARIO=u.ID_USUARIO AND m.CLAVE='FESE')
                    OR (r.PUEDE_ADMINISTRAR_USUARIOS=1 AND u.ES_NACIONAL=1) THEN 1 ELSE 0 END AS bit) accesoFese
            FROM dbo.ING_USUARIO u JOIN dbo.CAT_ROL r ON r.CLAVE=u.ROL ORDER BY u.USUARIO
            """)).ToList();
        var individuales = (await permisos.Cuentas()).ToDictionary(p => p.IdUsuario);
        var excepciones = (await permisos.Excepciones()).ToHashSet();
        foreach (var c in cuentas)
        {
            var p = individuales.GetValueOrDefault(c.IdUsuario);
            c.HabilitaCarga = p?.HabilitaCarga ?? true;
            c.HabilitaActualizacion = p?.HabilitaActualizacion ?? true;
            c.VersionPermisos = p?.Version ?? 0;
            c.ExcepcionCarga = excepciones.Contains(new(c.IdUsuario, "CARGA"));
            c.ExcepcionActualizacion = excepciones.Contains(new(c.IdUsuario, "ACTUALIZACION"));
        }
        return Ok(cuentas);
    }
    public sealed record CambioOperacion(string Clave, bool? Habilitada, long Version);
    public sealed record CambioPermiso(bool? HabilitaCarga, bool? HabilitaActualizacion, long Version, CambioOperacion? Excepcion = null);
    [HttpGet("operaciones")]
    public async Task<IActionResult> Operaciones()
    {
        await acceso.Actual(User, administra: true);
        return Ok(await permisos.Generales());
    }
    [HttpPut("operaciones")]
    public async Task<IActionResult> CambiarOperacion(CambioOperacion request)
    {
        var actor = await acceso.Actual(User, administra: true);
        if (request.Clave is not ("CARGA" or "ACTUALIZACION") || request.Habilitada is null || request.Version < 1)
            return BadRequest(new { mensaje = "Seleccione una operación y su estado vigente." });
        if (!await permisos.CambiarGeneral(request.Clave, request.Habilitada.Value, request.Version, actor.IdUsuario))
            return Conflict(new { mensaje = "La configuración cambió. Actualice la vista e intente nuevamente." });
        return Ok(await permisos.Generales());
    }
    [HttpPut("usuarios/{id:int}/permisos")]
    public async Task<IActionResult> CambiarPermisos(int id, CambioPermiso request)
    {
        var actor = await acceso.Actual(User, administra: true);
        var excepcion = request.Excepcion;
        if (excepcion is not null && (excepcion.Clave is not ("CARGA" or "ACTUALIZACION") || excepcion.Habilitada is null || excepcion.Version < 1))
            return BadRequest(new { mensaje = "Indique la operación cerrada y su versión." });
        if (excepcion is null && (request.HabilitaCarga is null || request.HabilitaActualizacion is null || request.Version < 0))
            return BadRequest(new { mensaje = "Indique ambos permisos y su versión vigente." });
        await using var db = factory.Auth();
        var existe = await db.ExecuteScalarAsync<bool>("""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1 FROM dbo.ING_USUARIO u JOIN dbo.CAT_ROL r ON r.CLAVE=u.ROL
                WHERE u.ID_USUARIO=@id AND u.HABILITADO=1 AND r.HABILITADO=1
                  AND (@esExcepcion=0 OR r.PUEDE_CARGAR=1)
                  AND ((r.PUEDE_ADMINISTRAR_USUARIOS=1 AND u.ES_NACIONAL=1)
                    OR EXISTS (SELECT 1 FROM dbo.ING_USUARIO_MODULO m WHERE m.ID_USUARIO=u.ID_USUARIO AND m.CLAVE='FESE'))
            ) THEN 1 ELSE 0 END AS bit)
            """, new { id, esExcepcion = excepcion is not null });
        if (!existe) return BadRequest(new { mensaje = "La cuenta debe estar activa, tener acceso a FESE y contar con un rol que permita cargar para recibir una excepción." });
        if (excepcion is not null)
        {
            if (!await permisos.CambiarExcepcion(id, excepcion.Clave, excepcion.Habilitada!.Value, excepcion.Version, actor.IdUsuario))
                return Conflict(new { mensaje = "El cierre general cambió. Actualice la vista e intente nuevamente." });
            return Ok(new { mensaje = "Excepción individual actualizada." });
        }
        if (!await permisos.CambiarCuenta(id, new(request.HabilitaCarga!.Value, request.HabilitaActualizacion!.Value), request.Version, actor.IdUsuario))
            return Conflict(new { mensaje = "Los permisos cambiaron. Actualice el listado antes de editar." });
        return Ok(new { mensaje = "Permisos FESE actualizados." });
    }
    public sealed record Asignacion(bool Habilitado);
    [HttpPut("usuarios/{id:int}/acceso")]
    public async Task<IActionResult> Asignar(int id, Asignacion request)
    {
        var u = await acceso.Actual(User, administra: true);
        if (id == u.IdUsuario && !request.Habilitado) throw new ArgumentException("No puede retirarse su propio acceso.");
        await using var db = factory.Auth();
        if (!await db.ExecuteScalarAsync<bool>("SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.ING_USUARIO WHERE ID_USUARIO=@id) THEN 1 ELSE 0 END", new { id })) throw new ArgumentException("Usuario inexistente.");
        await db.ExecuteAsync(request.Habilitado
            ? "INSERT dbo.ING_USUARIO_MODULO(ID_USUARIO,CLAVE) SELECT @id,'FESE' WHERE NOT EXISTS(SELECT 1 FROM dbo.ING_USUARIO_MODULO WHERE ID_USUARIO=@id AND CLAVE='FESE')"
            : "DELETE dbo.ING_USUARIO_MODULO WHERE ID_USUARIO=@id AND CLAVE='FESE'", new { id });
        return Ok(new { mensaje = "Acceso FESE actualizado. El superusuario nacional conserva acceso por su rol." });
    }
    [HttpPost("usuarios")]
    public async Task<IActionResult> CrearUsuario(UsuarioRequest request)
    {
        await acceso.Actual(User, administra: true);
        await using var db = factory.Auth();
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.Serializable);
        var rol = await db.QuerySingleOrDefaultAsync<RolCatalogo>("SELECT CLAVE Clave,NOMBRE Nombre,PUEDE_CARGAR PuedeCargar,PUEDE_ADMINISTRAR_USUARIOS PuedeAdministrarUsuarios,NACIONAL_OBLIGATORIO NacionalObligatorio FROM dbo.CAT_ROL WHERE CLAVE=@Rol AND HABILITADO=1", request, tx)
            ?? throw new ArgumentException("Rol inválido.");
        UsuarioValidator.Validar(request, true, reglas.Value, rol);
        if (await db.ExecuteScalarAsync<bool>("SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.ING_USUARIO WHERE USUARIO=@Usuario) THEN 1 ELSE 0 END", request, tx)) throw new ArgumentException("Ya existe ese usuario; asígnele acceso FESE desde la lista.");
        if (request.IdEntidad.HasValue && !await db.ExecuteScalarAsync<bool>("SELECT HABILITADO FROM dbo.CAT_ENTIDAD WHERE ID_ENTIDAD=@IdEntidad", request, tx)) throw new ArgumentException("Entidad inválida.");
        var id = await db.ExecuteScalarAsync<int>("INSERT dbo.ING_USUARIO(USUARIO,NOMBRE,PASSWORD_HASH,ROL,ES_NACIONAL,ID_ENTIDAD) OUTPUT inserted.ID_USUARIO VALUES(@Usuario,@Nombre,@hash,@Rol,@EsNacional,@IdEntidad)", new { Usuario = request.Usuario.Trim(), Nombre = request.Nombre.Trim(), hash = BCrypt.Net.BCrypt.HashPassword(request.Password, reglas.Value.BCryptWorkFactor), request.Rol, request.EsNacional, request.IdEntidad }, tx);
        await db.ExecuteAsync("INSERT dbo.ING_USUARIO_MODULO(ID_USUARIO,CLAVE) VALUES(@id,'FESE')", new { id }, tx);
        await using var fese = factory.Modulo("FESE");
        if (!string.Equals(db.DataSource, fese.DataSource, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Autenticación y FESE deben estar en el mismo servidor.");
        await db.ExecuteAsync($"INSERT [{fese.Database}].dbo.FESE_CREDENCIAL(ID_USUARIO,REQUIERE_CAMBIO) VALUES(@id,1)", new { id }, tx);
        await tx.CommitAsync();
        return Ok(new { idUsuario = id });
    }
    [HttpPut("usuarios/{id:int}")]
    public async Task<IActionResult> EditarUsuario(int id, UsuarioRequest request)
    {
        var u = await acceso.Actual(User, administra: true);
        await usuarios.Editar(id, request, u.IdUsuario);
        return Ok(new { mensaje = "Cuenta central actualizada; el cambio también aplica a sus otros sistemas." });
    }
    [HttpPut("usuarios/{id:int}/estado")]
    public async Task<IActionResult> EstadoUsuario(int id, Asignacion request)
    {
        var u = await acceso.Actual(User, administra: true);
        await usuarios.CambiarEstado(id, request.Habilitado, u.IdUsuario);
        return Ok(new { mensaje = "Estado de la cuenta central actualizado." });
    }
}
