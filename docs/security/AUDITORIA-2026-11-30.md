# KAN-169 · Auditoría de seguridad del 30 de noviembre de 2026

Revisión defensiva de Agentic Wellness sobre la base `e016d0f13242` del backend, con lectura de seis repositorios locales y consultas de configuración a AWS. **Entrega local preparada para revisión. Cierre P0 bloqueado por el informe firmado del proveedor y la validación de KAN-155.**

## Hallazgos por severidad

| Severidad | Hallazgo y evidencia | Estado |
|---|---|---|
| P0 | Credenciales locales y de demo en scripts, ejemplos y documentación del backend. Se identificaron también un secreto JWT de ejemplo y cadenas de PostgreSQL y Valkey con contraseña. | Retirados de la rama KAN-169. Los valores ya versionados se deben tratar como expuestos y rotar donde se hayan usado. El historial se conserva. |
| P0 | Gitleaks detectó un archivo de firma PKCS#12 en el historial de `antares-paciente`, commit `83614c4c6ae0`. | El propietario de publicación debe confirmar vigencia, revocar el certificado si aplica, emitir uno nuevo y revisar su uso en CI. |
| P0 | El aislamiento de salud a nivel PostgreSQL depende de las políticas de KAN-155. | Pruebas HTTP de acceso cruzado preparadas. Validación pendiente tras integrar KAN-155, junto con la comprobación directa de PostgreSQL con el rol real de aplicación. |
| P0 | Se requiere un pen test externo firmado. | Pendiente del proveedor, con alcance propuesto abajo. |
| P1 | El seeder de Auth restablecía la contraseña de un administrador existente al valor de bootstrap cuando volvía a ejecutarse. | Corregido. La prueba rota una contraseña, repite el seeding y verifica que solo funciona la nueva y que se conserva el rol. |
| P0 | `ai-service/scripts/seed_erp_agents.py` contiene una clave interna literal que coincide con un valor del `.env` local ignorado. La detección también aparece en `5622638655b7`. No se probó su vigencia contra un servicio. | El equipo de AI debe retirar el literal, rotar la clave compartida y suministrarla mediante configuración local o Secrets Manager. |
| P1 | Auth usa Identity y JWT con refresh rotatorio. La base revisada no exige MFA para administradores en el login. El modelo consultado guarda el valor de refresh recuperable en la BD. | MFA y revocación de sesión de administradores se validan con KAN-155. Revisar invalidación de JWT ya emitidos y almacenamiento de hash del refresh en un cambio coordinado. |
| P2 | Una prueba PostgreSQL existente falla al aplicar el filtro por acción del listado general de auditoría. EF Core no traduce `Action.ToString()` dentro de `ILike`. | Reproducido en `AuditActivityLogPostgresTests.FiltrosSql_CombinadosFechasInclusivasActorYBusquedaLiteral`. El control de permisos sobre la tabla pasa. |

## Secretos y reglas de exclusión

Gitleaks 8.30.0 examinó archivos versionados y no ignorados, junto con `.env*` y `appsettings*.json` locales, e historial local alcanzable desde refs de Git (`--all --full-history`). Se excluyeron `node_modules`, `dist`, `bin`, `obj` y `.worktrees`, y se limitó la muestra de archivos a 4 MiB. Una revisión adicional de texto buscó contraseñas cortas, DSN y URI con credenciales en archivos versionados. Los informes contienen solo rutas, reglas, líneas y referencias de commits. Las cifras son alertas crudas de Gitleaks.

| Repositorio | Archivos de trabajo | Alertas actuales | Alertas históricas | Observación |
|---|---:|---:|---:|---|
| `coppAddresdBack` | 3.500 | 39 | 22 | Alertas en configuraciones locales, copias ignoradas de compilación y fixtures. La búsqueda adicional detectó valores de ejemplo en código y docs. Corrección en la rama KAN-169. |
| `coppaddresd-front` | 1.609 | 0 | 0 | La búsqueda adicional detectó candidatos de QA y DSN en `e2e/seed/seed-e2e.py` y `scripts/test-geo.py`. Revisar uso y externalizar donde corresponda. |
| `antares-paciente` | 1.595 | 18 | 12 | Alertas genéricas en binarios GLB, configuración de prueba y código. El historial contiene PKCS#12 y tres alertas de configuración Firebase en `da563f62fffb`. Revisar restricciones de las claves Firebase y credenciales de QA en `scripts/qa/`. |
| `ai-service` | 301 | 6 | 2 | `.env` local ignorado, con candidatos de proveedor, y alertas versionadas en un script y un fixture. Revisar también DSN de ejemplo. |
| `food-ai-service` | 7.095 | 2 | 0 | Dos alertas en `.env` local ignorado. |
| `coppadresdWeb` | 105 | 0 | 0 | Las coincidencias de la búsqueda adicional en `src/account/content.ts` corresponden a texto de interfaz. |

La rama KAN-169 deja los hallazgos de otros repositorios para sus propietarios. El reescaneo de la rama encontró 13 alertas genéricas en fixtures, un README de pruebas y una referencia a una migración. No aparecieron claves de proveedor en ese árbol. El backend ahora ignora `.env*` y `appsettings*.json` sensibles. Las plantillas `.env.example` y `appsettings.Example.json` se pueden versionar con valores vacíos o públicos. Las 37 configuraciones locales encontradas en el backend principal estaban ignoradas y fuera del índice. `ai-service` ignora el `.env` encontrado y deja variantes como `.env.local` y `.env.production` fuera de la regla. Móvil, Food AI y web también dejan `.env.production` fuera de su regla. El `.env.production` rastreado de móvil contiene rutas, banderas e identificadores `VITE_*` públicos, sin credenciales identificadas. Aplicar una regla `.env*` con excepciones explícitas a archivos públicos en los repositorios correspondientes.

Los scripts del backend reciben credenciales de la configuración local. Para Python, usar `DB_DSN` o la configuración de libpq (`PGPASSWORD` o `.pgpass`), y `COP_DEMO_PASSWORD` para scripts que crean o actualizan cuentas demo. El chequeo de integración usa `COP_TEST_DB_CONNECTION` y el smoke de Auth usa `COP_TEST_AUTH_PASSWORD`. Para la factoría EF de Telemedicina, configurar `TELEMEDICINE_CONNECTION` o `ConnectionStrings__DefaultConnection`. Para recuperar acceso administrativo usar el flujo de recuperación o una rotación administrada. La contraseña de bootstrap se aplica al crear la cuenta.

## Bitácora append-only

`InitialAuditSchema` concede `USAGE` en el esquema y `SELECT, INSERT` sobre `audit.activity_logs`. La prueba aplica la migración real en una BD desechable y usa `SET ROLE app_user`. Confirma que el rol carece de superusuario y `BYPASSRLS`, que otro rol es dueño de la tabla, que la inserción y lectura funcionan, y que `UPDATE`, `DELETE` y `TRUNCATE` fallan con SQLSTATE `42501`. Verificó que queda la fila original. El modelo de permisos existente satisface el control en el ambiente probado. Antes del cierre de producción, el operador debe comparar el rol efectivo, su membresía y los grants sobre la tabla con esa configuración.

Para repetir, preparar un PostgreSQL local desechable. Un rol administrador de pruebas debe poder crear bases y ejecutar `SET ROLE app_user`. Crear `app_user` como `NOSUPERUSER NOBYPASSRLS NOLOGIN` y configurar `COP_TEST_DB_CONNECTION` por un canal local. La prueba crea y elimina su propia base aislada.

```powershell
dotnet test tests/CoppAddresd.IntegrationTests --filter 'FullyQualifiedName~AuditAppendOnlyPostgresTests'
```

## RLS y acceso cruzado

Tras integrar KAN-155, sembrar en la API y BD locales dos organizaciones distintas, cada una con un coach autorizado, una persona sintética y un plan disponible. Fijar `COP_KAN155_TEST_URL` al origen raíz de la API local, `COP_KAN155_TENANT_A_PERSON` y `COP_KAN155_TENANT_B_PERSON` a los UUID y cargar `COP_KAN155_TENANT_A_TOKEN` y `COP_KAN155_TENANT_B_TOKEN` desde el entorno local. Cada prueba verifica primero 200 con el identificador esperado para ambos accesos propios y luego 403 o 404 para ambos cruces, en `GET /v1/people/{id}` y `GET /v1/people/{id}/plan`.

```powershell
dotnet test tests/CoppAddresd.IntegrationTests --filter 'FullyQualifiedName~Motor365TenantIsolationTests'
```

La prueba HTTP queda omitida mientras no exista el entorno de KAN-155. Para acreditar RLS, repetir el control positivo y el negativo en PostgreSQL con la identidad y el contexto de tenant usados por KAN-155. El rol de aplicación debe carecer de superusuario, `BYPASSRLS` y privilegios de propiedad que eviten la política. Verificar `app.person` y las tablas dependientes de salud cubiertas por esa rama. La prueba HTTP cubre la autorización de API. La consulta directa sigue pendiente y es necesaria para verificar la frontera de base de datos.

## Carga del Motor 365

Cada perfil sintético y reproducible ejecuta `WellnessEngine.Simulate` una vez y `WellnessEngine.PlanDay` para cada uno de los 365 días en memoria. El reloj por persona incluye construcción del perfil, simulación, menús y verificación de integridad. El p95 usa rango más próximo sobre 1.000 observaciones, excluidos 24 calentamientos. La medición cubre el motor y sus menús en proceso. Quedan fuera HTTP, colas, PostgreSQL, red e IA.

| Trabajadores | Personas | Días | p50 por persona | p95 por persona | p99 por persona | Total | Personas/s |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 1.000 | 365.000 | 13,84 ms | **17,65 ms** | 23,96 ms | 13,93 s | 71,80 |
| 8 | 1.000 | 365.000 | 46,61 ms | **73,86 ms** | 89,99 ms | 6,16 s | 162,47 |

Windows x64 build 26300, Intel Core Ultra 9 185H (16 núcleos, 22 hilos), 31,43 GiB RAM, .NET SDK 10.0.404 y runtime 10.0.15, Release. Motor de referencia 5.2. El brief pide medir p95 y no aporta un SLO para declarar un umbral aprobado.

```powershell
dotnet build scripts/Wellness365Load -c Release
dotnet run --project scripts/Wellness365Load -c Release --no-build -- 1000 1
dotnet run --project scripts/Wellness365Load -c Release --no-build -- 1000 8
```

## TLS, cifrado y autenticación

| Control | Evidencia y límite |
|---|---|
| TLS público | AWS API Gateway reportó `TLS_1_2` y estado `AVAILABLE` para ambos dominios ERP. CloudFront reportó `TLSv1.2_2021` y redirección a HTTPS para ambos sitios públicos. Verificación por configuración de AWS. Queda por acreditar el tramo privado desde el ingreso hasta cada servicio. |
| TLS PostgreSQL | El RDS activo identificado por etiquetas en `us-east-2` usa el grupo `default.postgres18`, con `rds.force_ssl=1` y mínimo `TLSv1.2`. No se inspeccionaron secretos de conexión de las tareas para confirmar su validación de certificados. |
| Reposo | La instancia RDS consultada reportó `StorageEncrypted=true`, clave KMS presente y `PubliclyAccessible=false`. Los buckets de objetos de aplicación y web consultados reportaron cifrado por defecto `AES256`. Verificación por configuración, sin inventario histórico por objeto o backup. |
| Hash de contraseña | Auth registra ASP.NET Core Identity y usa su `PasswordHasher` predeterminado. Identity V3 aplica PBKDF2-HMAC-SHA512 con sal y 100.000 iteraciones por defecto. La base revisada no configura bcrypt. [Implementación Identity](https://github.com/dotnet/aspnetcore/blob/v10.0.0/src/Identity/Extensions.Core/src/PasswordHasher.cs) · [Opciones predeterminadas](https://github.com/dotnet/aspnetcore/blob/v10.0.0/src/Identity/Extensions.Core/src/PasswordHasherOptions.cs) |
| Sesión y MFA | `JwtSettings` fija 15 minutos por defecto para el JWT. `AuthService` rota refresh y revoca los refresh al cerrar sesión o cambiar contraseña, según el flujo. `AuthController` usa cookies HttpOnly y Secure fuera de Development. En la base revisada no hay exigencia de un segundo factor para el rol Admin en el login. El OTP de paciente autentica por otro flujo. |

## Pen test externo

Solicitar un proveedor para un entorno autorizado con datos sintéticos. Alcance propuesto: superficies ERP y móvil, autenticación, recuperación, refresh y MFA, roles y aislamiento entre organizaciones, recursos clínicos y adjuntos, manejo de secretos e ingreso TLS. El proveedor debe entregar alcance efectivo, fecha, severidad, evidencia redactada, informe firmado y revalidación de correcciones. Pendientes contratar, acordar reglas y ventana de ejecución, provisionar identidades de prueba y recibir el informe.

## Verificación de la entrega

- Build de solución correcto, con 16 advertencias y 0 errores. Suite dirigida Wellness365 y matriz de roles con **165/165 aprobadas**.
- Prueba PostgreSQL append-only aprobada y teoría de tenants omitida por configuración pendiente. El PostgreSQL desechable fue 18.
- La suite completa sin configuración de integración en esa corrida registró 3.881 aprobadas, 320 omitidas y 250 fallidas. Entre las causas observadas figuran bases/configuraciones requeridas, y otras pruebas fallaron sin diagnóstico de causa en KAN-169. El filtro de auditoría también se reprodujo por separado con PostgreSQL configurado.
