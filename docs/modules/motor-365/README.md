# Persistencia del Motor 365

[Pruebas de aceptación del ajuste de plan con IA (KAN-162)](kan162-e2e.md)

[Inventario y reconciliación de identidad y del programa legado (AWA-115)](awa-115-migration.md)

`AppDbContext` y la migración `AddMotor365Persistence` definen el esquema
`app` para el motor v5.2. [ADR del Motor 365](../../decisions/2026-11-24-motor-365-dotnet.md)

| Tabla | Identidad y uso |
| --- | --- |
| `person` | `patient_id` es la PK y FK al perfil canónico. Contiene sexo, año de nacimiento, antropometría inicial, peso meta opcional, actividad, objetivo, ritmo, preferencias, fecha inicial y versiones. |
| `consent` | Vincula el paciente con el recibo existente de `app.legal_document_acceptances`. El recibo conserva el documento publicado, fecha, ámbito y revocación. La escritura futura valida que su usuario corresponda al perfil y que ambos recibos estén vigentes. |
| `screening` | `(person_id, submission_id)` identifica las 7 respuestas PAR-Q y 6 NQS. Cada respuesta admite 0, 1 o NULL. `answers_complete` es una columna generada. Todo NULL impide publicar la caché para ese envío mediante una FK compuesta al paciente y cuestionario completo. El worker debe comprobar la misma compuerta antes de invocar el cálculo y resolver las indicaciones clínicas aplicables. |
| `daily_log` | `(person_id, day)` y `(person_id, log_date)` son únicos. `log_date` es la fecha nominal del ordinal del plan. El día efectivo de cierre usa la zona local y el ancla de [KAN-131](../wellness-365/README.md#calendario-y-registros). El registro incluye adherencia, horas de sueño, energía, dolor, síntomas, peso/cintura opcionales y ejercicio completado. Los síntomas de referencia son `mareo`, `hambre`, `fatiga` e `insomnio`. La migración `AllowMotor365NauseaObservation` admite registrar también `nauseas` sin aplicar una regla adicional. Una lista vacía indica que no se reportaron síntomas. |
| `engine_params` | Cada versión es un objeto JSON, con versión de motor, autor, fecha y razón. Publicar un cambio implica insertar una nueva versión. |
| `plan_snapshot` | Caché reconstruible con clave `(person_id, plan_version, params_version)`, envío fuente y versión de motor. El servidor avanza la versión al aceptar nuevas entradas. Solo reutiliza la fila de la revisión y parámetros vigentes si corresponde al día y a las entradas verificadas. |
| `engine_event` | Decisiones v5.2 con persona, día, versión de plan, motor y parámetros, mensaje bilingüe y ajuste cuando aplica. |
| `audit_log` | Persona, acción, fecha y actor opcional. El actor por defecto usa `audit.user_id` que propaga el interceptor existente cuando hay contexto transaccional. El escritor del flujo registra las acciones de manera explícita. |
| `professional_review` | FK al par persona/envío de `screening` y a `erp.professionals`, con decisión, fecha y nota opcional. La autorización del profesional conserva el alcance clínico existente. |

La base impide valores fuera de rango para día, adherencia, sueño, energía,
dolor, actividad, antropometría y respuestas binarias. Los límites físicos de almacenamiento
son estatura hasta 300 cm, peso hasta 1.000 kg y cintura hasta 500 cm. La
elegibilidad clínica corresponde al motor. Las FK de historial restringen
borrados físicos con registros dependientes. El rollback elimina exclusivamente
los objetos del módulo y sus datos.

## Bitácora del Motor 365 en el ERP (KAN-151)

La ruta de Perfil 360 permite filtrar por fecha de registro UTC y tipo. Una
sesión ERP con acceso a esa persona y permiso `Program.Profile360View` puede
consultar la bitácora. Exportar requiere además `Program.Export` y deja un
registro de auditoría. No hay acceso desde sesiones de la app.

Las transiciones `pausa_ej` y `reanudar_ej` reflejan solo cambios de la
decisión efectiva de seguridad de ejercicio entre días consecutivos
persistidos. Se escriben junto con el cierre, con el día nominal, fecha UTC
de registro y versiones exactas de plan, motor y parámetros. No muestran
síntomas ni cambian el cálculo. No se crean a partir de proyecciones, de un
hueco sin decisión previa ni de la pausa de una inscripción legada.
El descanso programado sigue siendo un cambio de fase. El fin de la pausa de
seguridad no implica que haya una sesión programada o que deba realizarse.

Una corrección conserva los eventos anteriores para auditoría y la vista
muestra solo los que corresponden a la decisión efectiva vigente. No se
reconstruye el historial anterior a esta migración. El rollback de la
restricción de tipos se rechaza si ya existen las transiciones, para conservar
la evidencia. Primero desplegar la migración con la API y después el ERP.

Con la publicación gobernada de parámetros (AWA-141), el plan activo se
calcula con la versión efectiva, sin volver a registrar por ello las decisiones
semanales ya guardadas. La bitácora conserva su versión de origen. Cerrar un
día posterior no sustituye una decisión semanal anterior; corregir un cierre
que afecta esa semana sí puede dejar una nueva revisión, sin borrar la previa.

El recurso ERP privado `/api/v1/program/erp/patients/{patientId}/motor-timeline/follow-ups`
registra una nota, contacto, adherencia o evolución como observación del equipo.
`Professional` y `Nurse` reciben `Program.FollowUpView` y
`Program.FollowUpManage`. `ClinicalDirector` recibe solo lectura.
Se requiere también acceso vigente a Perfil 360 y una asignación activa a la
persona, incluso cuando la cuenta posee otros roles. `Admin` y
`CareCoordinator` no reciben acceso por esos roles. Las sesiones de la app
no pueden consultar ni registrar notas. El CSV conserva solo eventos del motor.

El cliente envía `Idempotency-Key` al crear. Un reintento idéntico no duplica
el registro ni su auditoría. La auditoría conserva actor, persona, acción y
hora, no el texto. El registro no escribe en el cierre diario ni en el motor.
Aplicar la migración y desplegar Auth/API antes del ERP. Si se revierte la
aplicación, conservar la tabla y sus registros, sin ejecutar el Down
destructivo con datos. Incluir la tabla en el inventario de custodia de KAN-170.

### Sesiones registradas por el equipo

`/api/v1/program/erp/patients/{patientId}/motor-timeline/sessions` usa la
misma identidad de persona y día nominal que `app.daily_log`. El cierre de
la app sigue siendo de solo lectura, y las observaciones del equipo no
recalculan el motor, no duplican el cierre y no se exportan en el CSV.
El ERP muestra por separado fecha local del día y hora UTC del registro.

`Program.ExerciseSessionView` y `Program.ExerciseSessionManage` tienen
la misma distribución por roles que el seguimiento, sin concesión a Admin
por defecto y siempre con Perfil 360 y asignación activa. La lista
pagina la última revisión de cada día y admite límites de fecha UTC.
`GET /day` devuelve el día, la prescripción efectiva, el cierre si existe
y las últimas 50 revisiones. `POST /{day}` solo registra ejercicios
prescritos, duración real entera y síntomas declarados. No permite días
futuros ni un día con ejercicio no disponible.

La primera inserción usa `expectedRevision: 0`. Una corrección requiere la
revisión actual y motivo. Se añade una fila, no se sobrescribe la anterior.
`Idempotency-Key` permite repetir el mismo envío sin duplicar la auditoría.
Si cambió el plan, el cierre o la revisión, la API devuelve conflicto y
el ERP preserva el borrador. La duración se escribe por separado y nunca
se rellena con lo prescrito.

El ensayo HTTP de `Motor365TimelinePostgresTests` usa PostgreSQL descartable.
Para incluir el navegador, iniciar una instancia local del ERP en el puerto
3061 y pasar `COP_KAN151_ERP_DIR` con el checkout que contiene el caso
`@real-session`. La prescripción del fixture HTTP es sintética. La prueba
de cierres valida por separado la lectura del Motor real con pausa y
reanudación. El test no contacta ningún entorno compartido.

## Historial de parámetros en el ERP (KAN-148)

En Configuración, una sesión ERP con el rol `clinical_admin` puede consultar y
comparar versiones publicadas. Cada revisión posterior a la referencia del
motor muestra versión, fecha, motivo y cuenta que publicó. La referencia nunca
expone el actor de la inicialización del primer plan.

- `GET /api/v1/erp/motor365/parameters/versions?before={version}&limit={limit}`
  lista revisiones en orden descendente, con cursor exclusivo.
- `GET /api/v1/erp/motor365/parameters/versions/{version}` devuelve la revisión
  inmutable y los valores que se publicaron.
- Esta lectura no cambia la política del endpoint legado de publicación.
  No implementa edición, recálculo, impacto futuro ni reversión.

La prueba de navegador usa PostgreSQL desechable y agrega dos versiones
sintéticas. Ejecuta `npm run test:kan148` desde `tests/CoppAddresd.Wellness365.E2E`
con `COP_KAN131_TEST_DB_CONNECTION` local y `COP_KAN130_ERP_DIR` apuntando al ERP.

## Pago, envío y Home

`paymentId → userId → patientId → submissionId → generationId`. La activación
y membresía pertenecen a KAN-116. El cuestionario v5.2 usa el par
`patientId, submissionId` del recorrido existente. La generación de
`11a44836` conserva el envío, intentos, lease y resultado de muestra en
`app.wellness_journey_generations`. Home puede mostrar `pending` o `running`
desde el envío aceptado y recuperar el mismo `generationId` con `latest`
después de recargar. El trabajo en segundo plano publica `ready` con los planes
y la bandeja o `failed` con reintento sobre el mismo ID.

El demo garantiza una generación por `payment_id` y rechaza cambios de
respuestas con `409`. El contrato propuesto usa una generación por
`(patientId, submissionId)` y contempla envíos versionados. La política para
un segundo pago de la misma persona y para corregir un envío se resuelve al
conectar el Motor 365 real. Las claves nuevas permiten correlacionar el envío
sin agregar dependencias a la migración de generación. La integración futura
debe reutilizar el envío, su idempotencia y el mismo ámbito de paciente/pago
al cambiar a resultados reales.
[Contrato de generación](https://github.com/LFDIAZDEV2209/coppAddresdBack/blob/11a44836/docs/architecture/wellness-365-generation-contract.md)

## Auditoría y alcance

La migración revoca `UPDATE`, `DELETE` y `TRUNCATE` a `PUBLIC` y al rol
`app_user` si existe, igual que el rol usado en la migración de signos
vitales. El trigger rechaza las tres operaciones incluso si el ejecutor
tiene los privilegios por propiedad o pertenencia a otro rol. En entornos
normales, usar un propietario de DDL separado del rol de ejecución y
confirmar el rol efectivo antes del despliegue. Reservar los cambios de
estructura al migrador.

Las FK aíslan las asociaciones por paciente. Las futuras lecturas y
mutaciones resuelven el perfil propio por JWT o por el alcance clínico del
ERP y filtran por ese paciente. El owner debe decidir el límite del tenant
y su relación con pacientes que reciben atención en varias clínicas antes
de habilitar RLS. Si se aprueba, el cambio requiere mapear esa pertenencia,
propagar el contexto dentro de cada transacción para pooling, separar roles
del worker y migrador, y probar accesos propios, ajenos y entre clínicas.

## SQL y prueba con PostgreSQL efímero

`db/schema.sql` es la referencia generada por `dotnet ef migrations script`
desde la migración anterior hasta `AddMotor365Persistence`. El archivo
contiene el DDL de esa migración, requiere el esquema precedente y omite la
escritura del historial de EF. Para desplegar se usa la cadena de EF.

Para ejecutar la prueba Npgsql, provisionar un PostgreSQL 16 efímero en un
puerto alternativo, crear una BD vacía con prefijo `copp_motor365_test_`
y crear el rol `app_user` como `NOLOGIN`. La conexión usa el propietario
desechable de la BD y se carga solo en el entorno de la prueba.

```powershell
$env:COP_MOTOR365_TEST_DB_CONNECTION = 'Host=127.0.0.1;Port=55434;Database=copp_motor365_test_local;Username=<owner>;Password=<efimera>'
dotnet test tests/CoppAddresd.IntegrationTests --filter 'FullyQualifiedName~Motor365MigrationPostgresTests'
Remove-Item Env:COP_MOTOR365_TEST_DB_CONNECTION
```

La prueba ejecuta los scripts Up y Down de EF sobre prerrequisitos mínimos,
verifica checks, cruces de paciente, privilegios y trigger de auditoría, y
compara inventario e historial con el estado anterior. Descartar la BD al
terminar.

## API v1 (KAN-130)

La API de CoppAddresd publica el OpenAPI de Motor 365 en
`/swagger/motor365/swagger.json`. Fuera de desarrollo también lo publica en
`/api/v1/openapi/motor365.json`, que es la ruta que el balanceador de producción
envía a la API (solo reenvía `/api/v1/*`; AWA-123). El [contrato versionado](../../api/motor365/v1/openapi.json)
describe las 13 operaciones y la [matriz de paridad](../../api/KAN-130-parity.md)
registra las diferencias con el kit v5.2. El listado de personas del ERP
usa `GET /api/v1/patients` con paginación y alcance.

Los recursos de persona,
planes, cierres y eventos viven bajo `/v1/people`. Los parámetros, catálogos,
auditoría y sonda de estado se publican bajo el mismo prefijo. El día se
calcula con la zona del perfil. El plan anual no incluye menús. El día
individual devuelve los cuatro menús y la sesión queda vacía cuando está
en pausa.

El perfil propio se resuelve desde el JWT. El ERP comprueba rol funcional,
permiso y alcance de paciente. Los términos y la privacidad se verifican
contra recibos vigentes del backend. Si el formulario requiere revisión,
se consulta la última decisión vinculada al envío antes de calcular.
El servidor fija las versiones al publicar cada revisión y mantiene el
historial de cambios y decisiones.

Los errores de `/v1` incluyen `code`, `message`, `messages.es`,
`messages.en` y `traceId`. La localización responde a `Accept-Language`.
Un catálogo sin revisión vigente devuelve `409 plan_locked` con
`status.code=content_review_unavailable`. La escritura directa de parámetros
devuelve `409 content_review_required` si rige el flujo de revisión.

Para verificar el OpenAPI y sus respuestas HTTP desde la raíz del repo:

```powershell
dotnet test tests/CoppAddresd.UnitTests --filter 'FullyQualifiedName~Motor365ApiContractTests'
```

La prueba valida la especificación servida por el host en modo Production
y la compara con el archivo versionado. Para actualizarlo tras un cambio
intencional:

```powershell
$env:COP_MOTOR365_OPENAPI_EXPORT = Join-Path (Get-Location) 'docs/api/motor365/v1/openapi.json'
try {
    dotnet test tests/CoppAddresd.UnitTests --filter 'FullyQualifiedName~OpenApi_publicado_es_valido'
} finally {
    Remove-Item Env:COP_MOTOR365_OPENAPI_EXPORT
}
```

El flujo de generación asíncrona existente conserva sus rutas y estados.
La [tabla de operaciones, roles, errores y gates](../../../.ai-coord/KAN130.md)
documenta el contrato, la prueba optativa en BD efímera y las decisiones de
integración pendientes.

### Cambio de ritmo desde la app (AWA-251)

`GET /api/v1/people/me/plan/pace` revisa el ritmo y `POST` lo cambia desde
mañana. Acelerar admite como máximo `MaxAccelerations` (2) dentro de una
ventana móvil de `AccelerationWindowDays` (182 días); antes el máximo era por
plan completo. Bajar el ritmo no cuenta ni tiene límite. La respuesta incluye
`accelerationsUsed` (solo las de la ventana), `accelerationsLimit` y
`accelerationsWindowDays`. Con el bloqueo `limit`, `fasterAvailableDay` y
`fasterAvailableDate` indican cuándo sale de la ventana la aceleración más
antigua, o van vacíos si cae fuera del plan. Regla confirmada el 2026-12-16
(pregunta 1 de la épica AWA-229).

### Días siguientes para compartir (AWA-249)

`GET /api/v1/people/me/plan/upcoming?days=N` (1 a 30, por defecto 6) devuelve
los días que siguen a hoy, hasta el final del plan: fecha, estado, metas de
nutrición, menú con sus opciones y ejercicio. Es una proyección de solo
lectura; los cierres y pesajes que lleguen después pueden cambiarla, y no
aplica el ajuste de IA. El día de hoy se sigue leyendo con `GET plan`, y
`GET plan/{day}` sigue sin admitir días futuros.

### Ejercicios de fuerza nuevos (AWA-252)

Un ejercicio del catálogo `exercise-catalog` con `pool` (`push`, `pull`, `legs`
o `core`) y `unlockWeek` (1 a 52) se suma a la rotación de su grupo desde esa
semana. Debe ser de categoría `Fuerza`, impacto `bajo` o `medio`, sin `slotOf`
y con un código que no esté en la referencia. Sin un catálogo publicado que los
incluya, la rotación es la del kit v5.2.

[`ejercicios-fuerza-borrador.json`](ejercicios-fuerza-borrador.json) trae 9
borradores (3 de empuje, 3 de jalón y 3 de core). **No los ha revisado un
profesional** y no tienen imagen. Para publicarlos se envía el archivo como
`payload` de un borrador de contenido `exercise-catalog` y se firma con el flujo
de revisión profesional. El editor de catálogo del ERP no crea este tipo de
ejercicio.

### Motor de ritmos v1.2, en espera (AWA-255)

`PaceEngineV12` es el port puro de `ritmo-engine.js` v1.2 con las 3
correcciones de AWA-254. **Nada lo llama**: el ritmo del plan sigue en
`WellnessPacePolicy`. El 2026-12-16 se decidió dejarlo para una ronda posterior
(pregunta 2 de la épica AWA-229); para conectarlo falta capturar los datos de salud que usa (insulina, TCA,
embarazo), el flujo de solicitud y aprobación y el proceso de los lunes. Sus
umbrales son un borrador sin validación profesional.

`Fixtures/ritmo-v12.json` se generó con el JavaScript corregido y las pruebas
`PaceEngineV12Tests` comparan las cifras campo a campo.

### Objetivo de Inicio

La respuesta autorizada de la app a `GET /api/v1/people/me/plan` incluye
`objective` con `goal` (`bajar`, `masa` o `def`), `initialWeightKg` y
`targetWeightKg` opcional. El peso inicial pertenece al plan y se distingue
de la medición del día (`measuredWeightKg`). Se usa la misma lectura del plan
y se conservan los controles de acceso y bloqueo. Las rutas con día o
identificador explícito y la vista ERP conservan su contrato anterior.

### Sesión de ejercicio del día (KAN-125)

`GET /api/v1/people/me/plan` y la lectura equivalente por paciente para ERP
incluyen `exercise`, con el patrón, la fase nominal, cuatro ejercicios, minutos
por ejercicio, dosis de fuerza, descripciones y guías ES/EN. Un plan pausado
devuelve `exercise: null`. La app no reconstruye una sesión local cuando existe
un plan del Motor 365. Los desbloqueos, la fase y la descarga se calculan por
la semana real del plan. El día 365 pertenece a la semana 52.

El plan anual `/v1/people/{id}/plan` conserva el formato compacto. En el plan
real, una racha puede variar la rotación, pero nunca adelantar un desbloqueo.
La dosis de masa usa las mismas series por nivel que los otros objetivos, con
RIR 1–2. Se conserva la simulación original del kit para la paridad v5.2. Los
snapshots anteriores a la revisión de esta política se reconstruyen en la siguiente
lectura anual sin cambiar los catálogos, las versiones de parámetros ni el esquema.

Para reproducir el recorrido, instalar las dependencias de la app y del host
de pruebas. Desde `tests/CoppAddresd.Wellness365.E2E`, configurar
`COP_KAN130_APP_DIR` con la ruta absoluta al checkout de la app y
`COP_KAN131_TEST_DB_CONNECTION` con PostgreSQL efímero, como se describe abajo.
Ejecutar `npm run test:exercise`. Se comprueban 365 días para cada objetivo y
la pantalla de ejercicio de la app en español e inglés.

El check de paridad en CI también compara días representativos del plan real
con `live-exercise-golden.json`. La referencia incluye desbloqueos con racha,
fronteras de fase, dosis de masa y la descarga del día 365. Es independiente
de `golden.json`, que conserva la salida original del kit.

## Energía del plan (KAN-123)

El motor calcula BMR por Mifflin–St Jeor con el peso del día: `10 × kg
+ 6.25 × cm − 5 × edad`, más 5 para M o menos 161 para F. El TDEE multiplica
ese resultado por 1.2, 1.375, 1.55 o 1.725 para las actividades 1 a 4. En
fase principal, bajar resta 10/15/20 %, masa suma 5/10/15 % y definir resta
5/10/12 % según el ritmo. Mantenimiento parte del TDEE sin ese porcentaje.
La meta suma el ajuste acotado a ±12 % del TDEE del día, se redondea a la
decena más cercana (empates hacia arriba) y respeta los pisos predeterminados
de 1200 kcal (F) y 1500 kcal (M).

Para una persona y un día comparables, con el resto fijo y BMR positivo, el
objetivo no disminuye al subir la actividad, el peso o la altura. Al subir
el ritmo, no sube para bajar/definir y no baja para masa. El piso y el
redondeo pueden producir empates. No se presupone monotonía entre días con
distintos registros, ajustes o fases.

El plan real decide mantenimiento a partir del pesaje observado al cierre:
para bajar/definir acepta `peso ≤ meta + 0.05` y para masa `peso ≥ meta − 0.05`.
Compara en decimal para incluir exactamente el límite registrado. El ajuste
se vuelve a acotar aunque cambie el TDEE sin un nuevo ajuste semanal. La
simulación del kit mantiene su comportamiento de referencia.

Para ejecutar la suite del navegador contra los endpoints canónicos y un
PostgreSQL local efímero, desde `tests/CoppAddresd.Wellness365.E2E`:

```bash
npm ci
npx playwright install chromium
COP_KAN131_TEST_DB_CONNECTION='<conexión a copp_motor365_test_* en puerto local no estándar>' npm run test:kan123
```

## Nutrición del día (KAN-127)

El plan real calcula proteína de 1.6/1.8/2.0 g por kg para bajar/masa/definir,
con un máximo de 2.2 g/kg incluso después del redondeo. La grasa parte de
24 % de las kcal si hay entrenamiento y de 28 % en descanso o mantenimiento.
El carbohidrato usa las kcal restantes. Para mantener un mínimo de 80 g,
primero se reduce la grasa y, si ni con cero grasa alcanza, se ajusta la
proteína al presupuesto restante. El motor valida que la suma 4P + 4C + 9F
no se aparte más de 3 % de la meta. La fibra tiene un piso de 25 g y se
calcula a razón de 14 g por 1000 kcal, redondeada al gramo. El agua usa
35 ml/kg y se redondea al múltiplo de 250 ml más cercano.

`GET /api/v1/people/{personId}/plan[/{day}]` devuelve
`nutrition: { kcal, proteinG, carbsG, fatG, fiberG, waterMl }` para el día
servido, con los mismos permisos y compuertas del calendario. Nutrición en
la app y Perfil 360 en ERP usan este bloque para mostrar las metas. Los
totales de platos y el registro de agua de la app no son las metas.

Para repetir la prueba de extremo a extremo desde
`tests/CoppAddresd.Wellness365.E2E`, instala dependencias de Node de los
tres checkouts y Chromium de Playwright. Usa una base PostgreSQL local
efímera y ambos clientes que consumen el campo `nutrition`.

```sh
COP_KAN131_TEST_DB_CONNECTION='<conexión a copp_motor365_test_* en puerto local no estándar>' \
COP_KAN130_APP_DIR='<checkout app>' COP_KAN130_ERP_DIR='<checkout ERP>' npm run test:kan127
```

### Sincronización de Antares y Perfil 360 (KAN-153)

`GET /api/v1/people/me/plan?includeSync=true` para Antares y
`GET /api/v1/people/{id}/plan?includeSync=true` para el ERP incluyen `sync`.
El ERP conserva la política `Program.Profile360View` y el alcance por persona.
En Antares, la API resuelve el vínculo con la sesión y valida el acceso al plan.
La respuesta ordinaria permanece disponible sin el parámetro.

El plan contiene `today`, `todayLocalDate`, `timeZoneId`, `engine_ver` y
`params_version`. La proyección opcional incorpora `personId` y hasta 28 días
del historial por defecto, indicando `fromDay` y `throughDay`. En la vista anual
de Antares se solicita `historyDays=365`. Los cierres incluyen fechas
persistidas, adherencia, mediciones y ejercicio, con `null` para mediciones
ausentes. Los eventos proyectados usan los parámetros del plan. Con revisión
gobernada, las decisiones semanales ya registradas conservan su propio
`params_version`. Las listas vacías indican que no hay entradas en la ventana.
La variante `/plan/{day}` termina la ventana en el día solicitado.
El informe Año 365 sigue usando su lectura histórica mensual.

La cola de Antares envía `PUT /api/v1/people/{personId}/logs/{day}?createIfAbsent=true`
con el identificador recibido del plan. El servidor verifica que siga siendo la
persona vinculada a la sesión. Si falta la fila, registra el cierre. Si los
hechos normalizados coinciden con la fila, devuelve el mismo `204` sin nueva
revisión. Si difieren, responde `409 log_already_recorded` y Antares vuelve a
consultar el plan del día en conflicto. La operación usa la transacción
serializable y la clave persona/día existentes. Un conflicto transaccional
reinicia la lectura desde la fila confirmada, con hasta dos reintentos.
Las correcciones de los consumidores existentes conservan su operación
ordinaria. Desplegar el backend antes del cliente que envía este modo.

## Menú diario y cambio de plato (KAN-124)

El Motor 365 reparte la meta calórica en desayuno, almuerzo, merienda y
cena (25 %, 35 %, 15 % y 25 %). FD/TPL determinan los alimentos, porciones
y macros. El menú base se corrige si el redondeo de referencia deja el día
fuera de ±8 % de la meta. Se excluyen carnes y pescados para dieta
vegetariana y lácteos para la preferencia sin lácteos, tanto en el plato base
como en cualquier opción. Dos cierres consecutivos con adherencia inferior
a 60 % activan el menú simplificado el día siguiente.

La consulta de calendario `GET /api/v1/people/{personId}/plan[/{day}]?includeMenu=true`
añade `mealPlan` sin cambiar la meta `nutrition`. Cada comida trae una
`targetKcal` y una lista `options` ordenada, con el plato base primero.
Las opciones llevan ID de plantilla, nombres ES/EN, gramos y macros sin
redondear. El motor descarta platos con los mismos alimentos y opciones que
solo podrían sustituir al plato base alterando los macros diarios más de
8 % o sacando las kcal del margen permitido. El modo simplificado publica
como máximo una alternativa por comida. Si no hay una compatible, no se
ofrece el cambio. La app vuelve a validar esos límites al combinar varias
elecciones. La selección no modifica el calendario ni la meta del motor.

Para repetir los escenarios de PostgreSQL y el cambio de plato en Chromium
desde `tests/CoppAddresd.Wellness365.E2E`:

```sh
npm ci
npx playwright install chromium
COP_KAN131_TEST_DB_CONNECTION='<conexión a copp_motor365_test_* en puerto local no estándar>' \
COP_KAN130_APP_DIR='<checkout de la app con KAN-124>' npm run test:kan124
```

Sin el checkout de la app, se ejecuta solo la matriz HTTP (días 1, 30, 90,
180 y 365, variantes de preferencias y umbral de adherencia). El host de
prueba usa sesión de fixture y el repositorio real de PostgreSQL.

## Caché y observabilidad (KAN-128)

El plan anual busca la PK de `app.plan_snapshot` con la versión actual del
plan y de parámetros. Antes de atender un hit, la API vuelve a comprobar el
alcance, los recibos vigentes y la elegibilidad. El contenido debe coincidir
con el envío, motor, edad y día efectivo. Los cierres y cambios de perfil
avanzan la revisión. Publicar parámetros invalida las lecturas siguientes
sin modificar el perfil. Cambiar el día o la edad efectiva reemplaza el
artefacto de la misma clave. Un payload sin la revisión interna vigente
del cálculo energético o nutricional se trata como miss y se reconstruye bajo demanda,
sin alterar la versión pública del motor.

En un miss anual la API calcula y guarda la proyección. El día individual
y los cierres evalúan solo la línea temporal hasta hoy. Los cierres guardan
decisiones en su transacción y, después del commit, pueden encolar el plan
anual. Las lecturas diarias también lo encolan. La cola local tiene capacidad
de 128 personas, un consumidor y deduplicación por persona en espera o en
proceso. Si se llena o se reinicia la instancia, la lectura anual sigue
reconstruyendo el plan. El worker vuelve a resolver el contexto vigente.
No se hace un barrido masivo al cambiar parámetros. El upsert es idempotente
entre réplicas y no reemplaza un artefacto producido desde una vista más nueva.

Los snapshots no tienen TTL por tiempo. Se invalidan lógicamente según las
entradas y el día. Las revisiones históricas existentes no se eliminan por
este cambio. La persistencia de la caché no es requisito para devolver el
plan calculado si falla su escritura. Las lecturas de planes usan
`REPEATABLE READ` para ver entradas y versiones coherentes y solo guardan
cambios del ancla de calendario. Ante un conflicto al actualizar el ancla,
la lectura reintenta hasta dos veces con un estado nuevo. Las escrituras
de datos de negocio conservan el aislamiento serializable y no se reintentan
por esta regla.

El meter y la fuente de trazas se llaman `CoppAddresd.Motor365`. La latencia y
los errores se separan por operación (`annual`, `day`, `calendar`, `events` y
`background`). Se registran bloqueos de elegibilidad, ajustes al confirmar
una revisión, resultados de caché anual y fallos de escritura de caché. Las
métricas incluyen la versión de motor y no incluyen identificadores de persona.
Las trazas de cálculo usan un HMAC truncado a 128 bits de la identidad.
Configurar `Motor365__TraceKey` con el mismo secreto aleatorio en las instancias
si se requiere correlación entre ellas. Sin configuración la clave es efímera
por proceso. El colector del entorno debe suscribirse al meter y ActivitySource.
Los logs de aplicación redactan las rutas de paciente y no registran
perfiles, identificadores directos, tokens ni el contenido de los planes.

### E2E de caché y carga

La suite Playwright optativa usa el host de pruebas de KAN-131 en Release y
un PostgreSQL local vacío con prefijo `copp_motor365_test_` y puerto alternativo.
El navegador llama a los endpoints reales de `/v1` con JWT sintéticos. No se
simulan el cálculo, el almacenamiento, el control de versiones ni el JSON
devuelto. La página del fixture no representa la app ni el ERP desplegados.

Desde `tests/CoppAddresd.Wellness365.E2E`, con PostgreSQL efímero y las
variables disponibles solo para el proceso de pruebas:

```bash
npm ci
npx playwright install chromium
export COP_KAN131_TEST_DB_CONNECTION='Host=127.0.0.1;Port=55438;Database=copp_motor365_test_kan128;Username=<owner>;Password=<efimera>'
npm run test:kan128
COP_KAN128_LOAD=1 PLAYWRIGHT_JSON_OUTPUT_FILE=kan128-results.json npm run test:kan128 -- --reporter=list,json
```

Descartar la BD al terminar. Usar una BD nueva para comparar corridas de
rendimiento. La suite escribe revisiones y publica parámetros de prueba.

- **Frescura.** Cambia el perfil, escribe un cierre y publica parámetros por
  API. Un `200` con datos anteriores falla de inmediato. Solo se reintenta
  un `503` marcado como reintentable mientras termina el recálculo. El
  cambio de parámetros se verifica sin forzar otra escritura del paciente.
- **Carga.** Siembra 1.000 personas sin snapshots y usa ocho solicitudes
  simultáneas. Mide el p95 cliente desde el envío hasta leer y decodificar
  el JSON. Hace un pase anual y uno diario, y luego repite ambos. El primer
  pase diario puede reutilizar el trabajo del anual. Los cuatro pases
  validan versiones y exigen p95 menor a 300 ms para el año y 150 ms para
  el día. El JSON incluye el número de respuestas obsoletas por pase.
- **Medición de caché.** El fixture escucha un contador `Counter<long>` de
  .NET con meter `CoppAddresd.Motor365`, instrumento
  `motor365.plan.cache.requests` y etiqueta `result=hit|miss`. La relación
  es `hits / (hits + misses)` de las lecturas anuales, sin contar el worker.
  Sin muestras se informa `null`, no 0 %. No se infieren hits por
  latencia ni por la existencia de una fila en la BD.

La suite también comprueba que el worker materializa el snapshot después
de una lectura diaria, que el plan anual no conserva el día previo y que
un snapshot caliente no evita la revocación de consentimiento. La traza
de la respuesta contiene un seudónimo, no el identificador del paciente.
El reporte se adjunta como `kan128-load.json`. La corrida local no valida
capacidad ni exportación de telemetría de un entorno desplegado.

## Ajustes diarios con cierres reales (KAN-132)

La recomendación del día local usa el cierre confirmado del ordinal anterior.
Dos cierres consecutivos bajo el 60 % simplifican el menú. Los días sin
cierre cortan la racha, no cuentan como baja adherencia y no generan por sí
solos un aviso de racha rota. Después del día 14, un cierre bajo que
interrumpe una racha reduce la carga del día siguiente.

- Se baja un nivel (hasta el mínimo) por menos de 5,5 horas de sueño,
  energía de 2 o menos, o cansancio. No se suman reducciones. El dolor
  moderado limita la sesión a ejercicios de bajo impacto. Desde 7, el
  ejercicio queda en pausa durante los dos días siguientes al cierre.
- Un cierre con mareo pausa el ejercicio del día siguiente. Si ya se había
  registrado mareo en el mismo plan, el mensaje sugiere consultar a un
  profesional. No se emite un diagnóstico ni se contacta a terceros.
- Mareo y hambre impiden bajar la meta diaria frente al día anterior y
  vetan un recorte semanal que se aplicaría a ese día. Si costó dormir,
  la cena pasa del 25 % al 20 % de la energía diaria y la diferencia se
  traslada al almuerzo. El aviso sugiere adelantar la cena sin fijar una hora.
- Una racha de 7 o 14 cierres con al menos el 60 % de adherencia adelanta
  la progresión de dosis una o dos semanas. La semana, la fase visible,
  la descarga y los desbloqueos del catálogo siguen el calendario. La
  pausa, el bajo impacto y la reducción de carga prevalecen sobre el avance.

El calendario autenticado y el detalle `/v1/people/{id}/plan/{day}`
exponen los motivos bilingües en `why` y la sugerencia de cena en
`lighterDinner`. Ausencia de ajustes significa `why: []`. No se incluyen
los valores crudos de sueño, energía, dolor ni la lista de síntomas en
estos campos. La simulación de referencia v5.2 no cambia.

La prueba Playwright de KAN-132 comprueba el cierre confirmado en Antares
y abre el día siguiente desde otra sesión de navegador. Con la base
efímera y el checkout de Antares configurados como en la
[guía de pruebas de Wellness 365](../wellness-365/README.md#prueba-de-los-dos-clientes),
ejecutar desde `tests/CoppAddresd.Wellness365.E2E`:

```sh
npx playwright test -c playwright.kan132.config.cjs
```

Esta prueba no necesita el ERP.

### KAN-133 · Decisiones semanales en modo real

- A partir del día 14 y cada siete días, se decide al registrar el último día
  de la semana o al constatar que ese día ya pasó. La meta resultante se usa
  desde el día siguiente. Una semana aún abierta no tiene evento.
- La tasa usa dos medias semanales de pesajes medidos. Se requieren ≥4 en la
  semana actual y ≥3 en la anterior. La adherencia se promedia en los siete
  días, con el valor de día faltante de KAN-131, y el hambre se cuenta solo en
  los registros de la semana actual, incluido su cierre.
- La cintura compara el último par de medidas reales separado por 14 días.
  La cintura inicial sirve de línea base del día 0. Si no existe un par,
  la cintura no modifica la decisión. Pausa y adherencia tienen prioridad
  sobre la regla de masa. Un recorte tampoco se aplica si el último cierre
  registra mareo o hambre, según la protección diaria de KAN-132. El límite acumulado sigue siendo ±12 % del TDEE.
- El cierre guarda el evento en `app.engine_event` dentro de su transacción.
  Si no hubo cierre, consultar eventos después de la semana materializa la
  decisión pendiente. Los reintentos de la misma revisión no duplican eventos.
  Una corrección del registro crea una nueva versión y el historial de ERP
  refleja la revisión vigente. La referencia simulada conserva el comportamiento
  del kit para las pruebas golden.
- `GET /api/v1/people/{personId}/weekly-events` devuelve solo las decisiones
  semanales (el contrato usa `k` para el tipo) con razones ES/EN, delta y tasa
  opcional. El ERP requiere el mismo permiso y alcance que Perfil 360. La API
  canónica conserva `GET /v1/people/{id}/events` para todos los tipos de evento.

Con PostgreSQL efímero, exporta `COP_KAN131_TEST_DB_CONNECTION` como en KAN-129
y ejecuta `npm run test:kan133` desde `tests/CoppAddresd.Wellness365.E2E`.
Para incluir el recorrido de Perfil 360 en Chromium, instala sus dependencias,
configura `COP_KAN130_ERP_DIR` con la ruta absoluta del checkout de ERP y
ejecuta `npx playwright install chromium` en el directorio de la suite.

### Panel Motor 365 de Perfil 360 (KAN-150)

`GET /api/v1/people/{patientId}/plan/overview` exige una sesión ERP con
`Program.Profile360View` y acceso a la persona. Usa el mismo calendario local y
las mismas compuertas que el plan de la app. Si el plan está bloqueado, devuelve
`409` con un motivo ES/EN y no devuelve el menú ni el seguimiento. El panel no
incluye ajustes opcionales del proveedor de IA ni selecciones de menú guardadas
solo en el dispositivo.

Además del ejercicio y menú base del día, devuelve los días de la semana de
programa hasta el día 365, los últimos peso y cintura **registrados**, los
cierres y un resumen de eventos no semanales. La proyección de ejercicio futuro
no cuenta como registro. Los ajustes semanales y el calendario Año 365
conservan sus lecturas existentes.

La prueba usa PostgreSQL local desechable, los clientes ERP y Antares y cuentas
sintéticas. Instala las dependencias de ambos clientes y luego ejecuta desde
`tests/CoppAddresd.Wellness365.E2E`:

```sh
npm ci
npx playwright install chromium
COP_KAN131_TEST_DB_CONNECTION='<conexión local a copp_motor365_test_*>' \
COP_KAN130_ERP_DIR='<ruta del checkout ERP>' \
COP_KAN130_APP_DIR='<ruta del checkout Antares>' \
npm run test:kan150
```
