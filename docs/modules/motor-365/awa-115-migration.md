# AWA-115 · Migración de identidad y programa legado a Motor 365

Este procedimiento prepara la reconciliación de [AWA-115](https://fyatech.atlassian.net/browse/AWA-115). La herramienta no corrige filas, vincula cuentas, crea planes ni cambia qué plan ve la app. No se ejecutó sobre la copia real de staging. El retiro de cédula como mecanismo de acceso pertenece a AWA-110 y no implica borrar el documento del perfil clínico.

## Identidades y fuentes de verdad

| Destino | Fuente y decisión de migración |
| --- | --- |
| `auth."Users"`, `app.patient_profiles`, `app.person` | Conservar `auth."Users"."Id"` y `app.patient_profiles.id` y su enlace 1:1. `app.person.patient_id` es esa misma PK, no se crea una segunda identidad. Mantener el índice único de `NormalizedEmail`. Un perfil sin cuenta puede ser legítimo (solo directorio clínico). Una coincidencia por correo, nombre, teléfono o documento no acredita titularidad y no autoriza vinculación ni fusión. Los casos sin correo utilizable, sin contraseña o acceso, con cuentas suspendidas o eliminadas, o con dudas de titularidad se resuelven aparte por los dueños de identidad y datos. |
| Objetivo, peso inicial y meta de `app.person` | Conservar los datos canónicos existentes. `program_enrollments` y `program_templates` no persisten un objetivo personal y una prescripción de nutrición no basta para inferirlo. Sin fuente aprobada o consentimiento del usuario para confirmarlo, no inventar un objetivo, valores antropométricos, preferencias ni un nuevo anclaje de calendario. |
| `app.consent` | Solo recibos reales desde `app.legal_document_acceptances` del usuario enlazado, con la versión vigente publicada y los códigos configurados de términos y privacidad del mismo idioma. Un documento o una firma histórica no sustituye los recibos vigentes. La API valida y vincula los recibos, no hacer `INSERT` directo. |
| `app.screening` y `app.professional_review` | Mantener el envío PAR-Q/NQS y su revisión exacta ya vinculados. Evaluaciones, respuestas clínicas o aprobaciones de otro expediente no equivalen a estas 13 respuestas ni a una decisión para este envío. Solicitar la evaluación o revisión cuando falte. |
| `app.daily_log` | Los `daily_checkins` históricos guardan avances y puntos, no la misma serie de datos que el cierre Motor 365. Conservar sus fechas y semanas en origen. Una importación posterior requiere correspondencia explícita de fecha local, ordinal, medidas y señales, y uso del contrato de cierre. No rellenar días inexistentes ni atribuir los días 366–581 al día 365. |
| `app.engine_params`, `app.plan_snapshot` y `app.engine_event` | Usar el motor, parámetros y catálogos publicados. No convertir las semanas o sus snapshots de tareas a snapshots del motor. El cálculo se solicita por el flujo existente y produce sus propias versiones y eventos, solo si pasan las compuertas de alcance, elegibilidad, fecha y contenido. |
| `app.audit_log` | Mantener el historial de origen en `audit.activity_logs`. Las operaciones de Motor 365 conservan sus propios eventos de auditoría. No duplicar ni reescribir datos históricos ni incluirlos en archivos de conciliación. |
| XP, racha y módulos retirados | Conservar `program_enrollments`, sus semanas y tareas, `xp_ledger`, `streak_states` y `streak_freezes`. `ProtocolRewardsRepository` ya lee el historial legado por paciente. No volver a acreditar esos puntos en `protocol_reward_entries`. Comparar historial y racha tanto al cambiar a Motor 365 como al revertir. La racha del plan nuevo se calcula con sus propios cierres y no equivale a una conversión de la racha histórica. Archivado o borrado de otros módulos requiere una decisión de retención por separado. El archivo de `default-83w` es una operación independiente que [no altera sus inscripciones](../../../scripts/README-archive-default-83w.md). |

## Inventario en copia de staging

Usar una copia autorizada de la base compartida de Auth y API con el esquema vigente y sin tráfico de usuarios ni integraciones salientes. Resolver la conexión desde el entorno seguro. Usar un rol de solo lectura con visibilidad completa de los esquemas consultados en la copia, no la sesión de un paciente ni el rol de ejecución de la app. RLS se aplica incluso a propietarios de ciertas tablas. El script fuerza que un resultado filtrado falle, en vez de interpretarlo como ausencia de datos. No desactivar RLS ni ampliar permisos en el entorno desplegado para generar el informe.

Desde la raíz del backend, ejecutar con `psql` y guardar las salidas en un directorio restringido fuera del repo. Se puede usar `-o` para obtener UTF-8 directamente de `psql`, sin la recodificación de la consola de Windows.

```sh
psql -X -qAt -f scripts/qa/kan-122-email-reconciliation-readonly.sql -o /ruta/restringida/identity-before.json
psql -X -qAt -f scripts/qa/awa-115-preflight.sql -o /ruta/restringida/before.json
```

El primer SQL revisa llaves persistidas y colisiones candidatas de Auth. Ejecutarlo sin `kan122_include_ids`. El segundo SQL agrega el vínculo perfil-cuenta, acceso a la app, enrollments, objetivos canónicos, puntos, rachas y las nueve tablas del motor. Ninguno autoriza una fusión. La normalización de correo de perfil en PostgreSQL es una aproximación al normalizador de .NET y no una prueba de que una cuenta está lista para el corte.

Los estados `active_83w_replan_checkpoint` son mutuamente excluyentes y suman las inscripciones activas enlazadas a plantillas con `total_weeks = 83`, aunque la plantilla esté archivada. Cada estado indica el primer control estructural observado. `requires_runtime_validation` no equivale a plan publicable. La API debe comprobar el alcance, el correo y acceso de la cuenta, los códigos legales configurados, la evaluación más reciente, edad e IMC, y la revisión y contenido aplicables. `active_83w_goal_coverage` mide objetivos canónicos existentes, no prueba que sean iguales a los históricos.

## Acceso al piloto sin una compra nueva

Una inscripción activa de 83 semanas puede dar acceso al piloto Motor 365 si el participante fue aprobado individualmente. El piloto está desactivado por defecto. En el entorno del piloto, habilitar `Motor365LegacyPilot:Enabled` y configurar una entrada `Motor365LegacyPilot:Grants:0` con `PatientId`, `UserId`, `EnrollmentId`, `Locale` (`es` o `en`) y `ExpiresAt` en UTC. Guardar las entradas en la configuración protegida del entorno y excluir las identidades del repositorio, Jira y los informes agregados. Deshabilitar el piloto o quitar la entrada revoca el acceso concedido por esa inscripción.

La API valida que la inscripción siga activa y vinculada al mismo perfil y cuenta Auth, que la cuenta tenga correo confirmado y acceso vigente a la app, y que estén aceptados los documentos publicados del idioma aprobado. El perfil Motor 365 debe tener sus recibos vinculados y una evaluación PAR-Q/NQS vigente. Los controles de plan y el acceso a expedientes de otros pacientes siguen aplicándose. Una compra redimida sigue la ruta de membresía existente, incluso si está vencida. El acceso por inscripción no crea pedidos, cobros ni registros de membresía.

Para incorporar a un participante, confirmar el acceso al correo y el objetivo actual, obtener los recibos por el flujo legal de la cuenta y registrar el cuestionario real por la API canónica con el alcance correspondiente. El cuestionario de bienvenida pagada sigue reservado a compras. La app ya puede mostrar un plan Motor 365 provisionado sin pasar por ese cuestionario. En un build que debe mostrar el flujo legal general para el piloto se usa el ajuste existente `VITE_ENFORCE_ACCOUNT_LEGAL_CONSENTS`.

## Ensayo de corte y reversa pendientes

1. Restaurar y verificar un respaldo de la copia. Registrar versión de esquema, commit, configuración de gates y origen de datos. Correr ambos informes con la misma copia congelada, detenerse ante errores de esquema o RLS y reconciliar duplicados exactos y candidatos con el equipo de identidad. Distinguir cuentas ERP, dependientes, pacientes sin cuenta y cuentas que no se pueden recuperar. Confirmar que las personas migradas mantengan acceso por correo antes de retirar el mecanismo anterior.
2. Acordar el manifiesto controlado de la cohorte, la procedencia de objetivo, el calendario y cómo manejar expedientes sin evidencia. Mantener el modo legado para las excepciones. En el ensayo aditivo conservar intactos el historial y las relaciones legadas. Procesar casos solo mediante el flujo canónico y sus permisos. `POST /v1/people` y `PUT /v1/people/{id}` validan la persona y el envío. `GET /v1/people/{id}/plan` recalcula/carga el plan mediante las compuertas existentes. La operación de escritura debe repetir el mismo `submissionId` solo con las mismas entradas. Un conflicto no se resuelve cambiando el ID y reintentando a ciegas.
3. Repetir el proceso con el mismo manifiesto. Comparar antes/después de ambas corridas, comprobar que no se crean personas, recibos, envíos, puntos ni planes duplicados y revisar la respuesta real de plan, objetivo, puntos e historial desde ambas aplicaciones con identidades controladas. Usar una comparación exacta dentro de la copia para verificar que se conservan los mismos `patient_id`, vínculos aprobados y filas de historial, no solo los mismos totales. No exportar filas ni identificadores a Jira.
4. Para ensayar la reversa, detener el trabajo de recálculo y mantener desactivado el corte de clientes. Restaurar la copia verificada o revertir únicamente escrituras del lote identificado con comprobación de la postimagen si se diseña una operación de reversa por lote. No borrar filas ajenas o recompensar de nuevo. Volver a generar ambos informes y repetir la verificación funcional en la copia restaurada. Esta herramienta no aplica ni revierte datos y no reemplaza el ensayo del respaldo ni el plan de reversa para un entorno con tráfico.

```sh
python scripts/qa/compare_awa115_reports.py --mode additive /ruta/restringida/before.json /ruta/restringida/after.json
python scripts/qa/compare_awa115_reports.py --mode rollback /ruta/restringida/before.json /ruta/restringida/restored.json
```

`additive` exige conservar los agregados de los perfiles, historia legada y recompensas nuevas ya existentes. Comprueba además el índice de Auth y enlaces rotos, compartidos y recibos con titular incorrecto. `rollback` exige igualdad de todos los agregados, incluidos los del motor. Ambos modos devuelven código 1 si fallan sus comprobaciones y 2 para informes incompatibles. Un resultado verde no certifica igualdad de filas, reglas clínicas ni autorización de despliegue.

## Ensayo aislado

Con Docker y la imagen local `postgres:18-alpine`, ejecutar `python -B scripts/qa/test_awa115_preflight.py`. Usa solo datos sintéticos en un contenedor efímero sin red ni volúmenes del proyecto. Cubre la repetición estable del informe, reconciliación tras una modificación y su reversa de fixture, titularidad e idioma de recibos, orden del último envío y revisión, y rechazo de conteos filtrados por RLS. No es el ensayo de una migración en staging.
