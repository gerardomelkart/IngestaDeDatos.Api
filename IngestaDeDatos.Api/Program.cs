using IngestaDeDatos.Api.Configuration;
using Microsoft.AspNetCore.Http.Features;
using IngestaDeDatos.Api.Data;
using IngestaDeDatos.Api.Logging;
using IngestaDeDatos.Api.Services;
using IngestaDeDatos.Api.Repositories;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

if (args.Contains("--verificar-fese"))
{
    try
    {
        var factory = new DbFactory(builder.Configuration, builder.Environment);
        await using var db = factory.Modulo("FESE");
        await using var auth = factory.Auth();
        if (!string.Equals(auth.DataSource, db.DataSource, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Autenticación y FESE deben estar en el mismo servidor.");
        await db.OpenAsync();
        await using var comando = db.CreateCommand();
        comando.CommandText = """
            SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.FESE_VERSION WHERE VERSION = 2)
                          AND EXISTS (SELECT 1 FROM dbo.FESE_VERSION WHERE VERSION = 3)
                          AND OBJECT_ID(N'dbo.FESE_VW_EXTRACTO_RDS', N'V') IS NOT NULL
                          AND OBJECT_ID(N'dbo.FESE_VW_CENTROS_CANONICOS', N'V') IS NOT NULL
                          AND OBJECT_ID(N'dbo.FESE_RDS_CENTRO_WEB', N'U') IS NOT NULL
                          AND OBJECT_ID(N'dbo.FESE_CARGA_CANCELADA_DATO', N'U') IS NOT NULL
                          AND OBJECT_ID(N'dbo.FESE_CARGA_ADVERTENCIA', N'U') IS NOT NULL
                          AND OBJECT_ID(N'dbo.FESE_CARGA_COMPARATIVO', N'U') IS NOT NULL
                          AND OBJECT_ID(N'dbo.FESE_CREDENCIAL', N'U') IS NOT NULL
                          AND COL_LENGTH(N'dbo.FESE_CARGA', N'COMPARATIVO_CAPTURADO') IS NOT NULL
                          AND COLUMNPROPERTY(OBJECT_ID(N'dbo.FESE_CARGA'), N'ARCHIVO', 'AllowsNull') = 1
                          AND COLUMNPROPERTY(OBJECT_ID(N'dbo.FESE_CARGA'), N'ADVERTENCIAS', 'AllowsNull') = 1
                          AND OBJECT_ID(N'dbo.FESE_ACEPTAR', N'P') IS NOT NULL
                          AND OBJECT_ID(N'dbo.FESE_CANCELAR', N'P') IS NOT NULL
                          AND HAS_PERMS_BY_NAME(N'dbo.FESE_VW_CENTROS_CANONICOS', N'OBJECT', N'SELECT') = 1
                          AND HAS_PERMS_BY_NAME(N'dbo.FESE_ACEPTAR', N'OBJECT', N'EXECUTE') = 1
                          AND HAS_PERMS_BY_NAME(N'dbo.FESE_CANCELAR', N'OBJECT', N'EXECUTE') = 1
                        THEN 1 ELSE 0 END;
            """;
        if (Convert.ToInt32(await comando.ExecuteScalarAsync()) != 1)
            throw new InvalidOperationException("El esquema FESE no está actualizado.");
        await auth.OpenAsync();
        await using var consulta = auth.CreateCommand();
        consulta.CommandText = "SELECT COUNT(*) FROM dbo.ING_MODULO WHERE CLAVE='FESE' AND HABILITADO=1";
        if (Convert.ToInt32(await consulta.ExecuteScalarAsync()) != 1)
            throw new InvalidOperationException("El módulo FESE no está habilitado.");
        Console.WriteLine("Esquema FESE y autenticación verificados.");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"No se pudo verificar FESE ({ex.GetType().Name}). Revise la configuración y las migraciones SQL.");
        Environment.ExitCode = 1;
    }
    return;
}

var requests = new HttpContextAccessor();
builder.Services.AddSingleton<IHttpContextAccessor>(requests);
using var fileLogs = new FileLogProvider(builder.Configuration, builder.Environment.ContentRootPath, requests);
builder.Logging.AddProvider(fileLogs);
builder.Logging.AddFilter<FileLogProvider>((category, level) => category?.StartsWith("IngestaDeDatos.Api", StringComparison.Ordinal) == true && level >= LogLevel.Information);
using var startupFactory = LoggerFactory.Create(logging => logging.AddConsole().AddProvider(fileLogs));
var startup = startupFactory.CreateLogger("IngestaDeDatos.Api.Arranque");

try
{
    startup.LogInformation("Inicio del proceso. Entorno {Environment}; modo {Mode}.", builder.Environment.EnvironmentName, args.Contains("--crear-superusuario") ? "crear-superusuario" : "servidor");
    builder.Services.AddOptions<ReglasDdcpOptions>().Bind(builder.Configuration.GetRequiredSection("Reglas")).ValidateDataAnnotations().Validate(x => x.EsValida(), "Reglas incompatibles con el esquema de DDCP.").ValidateOnStart();
    var reglas = builder.Configuration.GetRequiredSection("Reglas").Get<ReglasDdcpOptions>()!;
    builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = reglas.MaxArchivoBytes + reglas.MargenMultipartBytes);
    builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = reglas.MaxArchivoBytes + reglas.MargenMultipartBytes);
    builder.Services.AddSingleton<DbFactory>();
    builder.Services.AddScoped<IngestaDeDatos.Api.Fese.AccesoFese>();
    builder.Services.AddScoped<IngestaDeDatos.Api.Fese.PermisosFese>();
    builder.Services.AddScoped<IngestaDeDatos.Api.Fese.PasswordFese>();
    builder.Services.AddScoped<IngestaDeDatos.Api.Fese.PasswordFeseFilter>();
    builder.Services.AddScoped<IngestaDeDatos.Api.Fese.RepositorioFese>();
    builder.Services.AddSingleton<IngestaDeDatos.Api.Fese.LectorFese>();
    builder.Services.AddScoped<ICatalogosRepository, CatalogosRepository>();
    builder.Services.AddScoped<IUsuariosRepository, UsuariosRepository>();
    builder.Services.AddScoped<IDdcpRepository, DdcpRepository>();
    builder.Services.AddScoped<UsuariosService>();
    builder.Services.AddScoped<DdcpService>();
    builder.Services.AddControllers();
    builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? []).AllowAnyHeader().AllowAnyMethod()));

    if (args.Contains("--crear-superusuario"))
    {
        await using var bootstrap = builder.Build();
        using var scope = bootstrap.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<UsuariosService>().Bootstrap();
        startup.LogInformation("Inicialización del superusuario completada.");
        Console.WriteLine("Superusuario creado correctamente.");
        return;
    }

    var secret = builder.Configuration["Jwt:SecretKey"] ?? "";
    if (Encoding.UTF8.GetByteCount(secret) < 32)
    {
        throw new InvalidOperationException("Defina Jwt:SecretKey con al menos 32 bytes mediante user-secrets o variable Jwt__SecretKey.");
    }
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options => options.TokenValidationParameters = new TokenValidationParameters { ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ValidateIssuerSigningKey = true, ValidIssuer = builder.Configuration["Jwt:Issuer"], ValidAudience = builder.Configuration["Jwt:Audience"], IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)), ClockSkew = TimeSpan.FromSeconds(builder.Configuration.GetValue<int>("Jwt:ClockSkewSeconds")) });
    builder.Services.AddAuthorization();

    await using var app = builder.Build();
    app.UseRouting();
    app.UseMiddleware<RequestLogMiddleware>();
    app.UseCors();
    app.UseAuthentication();
    app.UseAuthorization();
    app.MapGet("/", () => new { estado = "OK" });
    app.MapControllers();
    app.Lifetime.ApplicationStarted.Register(() => startup.LogInformation("Servicio iniciado."));
    app.Lifetime.ApplicationStopping.Register(() => startup.LogInformation("Detención del servicio solicitada."));
    app.Lifetime.ApplicationStopped.Register(() => startup.LogInformation("Servicio detenido."));
    await app.RunAsync();
}
catch (Exception exception)
{
    var sqlNumber = exception is Microsoft.Data.SqlClient.SqlException sql ? sql.Number : (int?)null;
    startup.LogCritical("El proceso finalizó por un error. Tipo {ExceptionType}; código SQL {SqlNumber}; pila {StackTrace}.", exception.GetType().FullName, sqlNumber, exception.StackTrace);
    Environment.ExitCode = 1;
    Console.Error.WriteLine("No fue posible iniciar o completar el proceso. Revise los logs y la configuración.");
}


