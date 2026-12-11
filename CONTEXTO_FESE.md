# Continuidad FESE

FESE está publicado en https://cni03.sspc.gob.mx/fese/. Comparte IngestaDeDatos.Api con DDCP. El frontend es FESE.WEB y el esquema SQL está en FESE.BD.

## Ambientes y operación

Development usa FESE_DEV. Production usa FESE. La autenticación central pertenece a DDCP_DEV o DDCP según el ambiente. Consultar la configuración real antes de operar y mantener las credenciales fuera de Git y de los logs.

La API productiva corre en ingesta-api.service, puerto 5002, bajo /var/www/ingesta-api. La configuración externa está en /etc/ingesta-api/appsettings.Production.json. El frontend está en /var/www/front-fese. Apache publica /fese/ y envía /fese/api/ al mismo backend que DDCP. Rscript está configurado mediante FESE_RSCRIPT.

## Reglas funcionales

- Carga inicial para el mes anterior al actual, aceptación explícita del acuse y actualizaciones con histórico.
- Superusuario nacional puede admitir año declarado incorrecto en carga inicial, con advertencia. El corte se valida en la API.
- Cierre general con excepciones por cuenta. Comprobar permisos en backend y SQL.
- Reportes RDS y anual por años seleccionados. CNIEDT recibe una plantilla y obtiene el año de Llamadas 911.
- Histórico 2018 a septiembre de 2026 migrado a SQL. La corrección de México de marzo de 2019 transforma -26 en 0. Las entregas web aceptadas prevalecen sobre el origen para entidad y mes.
- El RDS y el reporte anual consultan FESE_VW_EXTRACTO_RDS, que normaliza etiquetas de centros (sin distinguir mayúsculas y acentos) e incidentes por código. El RDS transmite bloques mensuales comprimidos; el anual agrega en SQL y transmite bloques anuales comprimidos. Los datos y cargas originales se conservan para auditoría.
- Generar reportes y acuses al solicitarlos. Limpiar los temporales del exportador RDS.
- El formato FESE V.2.0 admite el encabezado Cantidad de D19 vacío o numérico si B18/D18 declaran el centro y B19/C19 contienen ID e Incidente. Si un centro declarado no tiene una estructura legible, se rechaza la validación en lugar de omitirlo. Las cantidades vacías o inválidas se registran como cero con advertencia.

## Publicación

Desde FESE.WEB ejecutar publicacion/publicar-fese.ps1 con NodeDir cuando corresponda. Compila frontend y API Linux, audita dependencias de producción, empaqueta, sube y abre SSH siiid. Ejecutar el comando instalar-fese.sh que imprime el script. El servicio compartido reinicia brevemente. Probar una consulta autenticada de DDCP y los flujos FESE después de publicar. El instalador conserva dos respaldos completos y limpia el paquete usado al tener éxito. Para el mantenimiento actual aplicar primero `migracion/normalizar_extracto_rds.sql` y después `estructura/03_confirmacion.sql` en FESE. El instalador exige las versiones 2 y 3 del esquema.

## Revisión de mantenimiento

Los endpoints GET exportar y GET cniedt conservan contratos antiguos. El frontend actual usa extracto-rds, rep-anual y POST cniedt. Verificar consumidores antes de retirar rutas.

La API utiliza FESE_VW_EXTRACTO_RDS como fuente de informes; la vista y FESE_ACEPTAR comparten las equivalencias de FESE_VW_CENTROS_CANONICOS. Las cargas nuevas registran sus centros canónicos en un catálogo pequeño.

La publicación ejecuta las pruebas Fese.Tests y verifica el esquema antes de detener el servicio. Las pruebas de SQL que escriben fixtures se limitan a FESE_DEV; en FESE usar verificacion/verificar_mantenimiento.sql (solo lectura). Medir los tiempos reales de informes y contrastar el último corte tras publicar.
