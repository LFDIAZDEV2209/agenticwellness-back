# KAN-149 · Revisión profesional del contenido del Motor 365

La revisión vincula una firma con un borrador inmutable, su versión base y su huella. Un administrador clínico puede preparar y publicar el borrador. Un revisor distinto necesita una licencia verificada y vigente que coincida con la matriz del servidor. La aprobación conserva identidad, número de licencia, vigencia, fecha y notas. La revocación conserva su propio actor, fecha y motivo.

El historial del ERP distingue las publicaciones de la revisión que realmente se utiliza para los parámetros de nutrición. Cada tipo de contenido se resuelve por separado. Si se pierde la aprobación activa, se usa la última revisión publicada de ese tipo que todavía tenga una firma válida. Si no existe, el servidor omite el menú o la sesión afectada, o bloquea el plan cuando faltan sus parámetros. Antares muestra un aviso localizado sin datos de la licencia. El contenido gobernado requiere una lectura en línea. Definición conserva las referencias aprobadas de parámetros y catálogos. El flujo de avisos de bienestar no cambia documentos de cuenta, consentimientos ni la revisión personal de screening.

## Catálogos y avisos

- **Alimentos.** Se versionan nombres, datos por 100 g, grupo, unidades y límites. Las alternativas aprobadas se evalúan dentro de las plantillas reales sin perder los filtros vegetarianos y sin lácteos. No se borra ningún ID histórico. El menú servido, sus cantidades y sus nombres provienen del mismo paquete.
- **Ejercicio.** Se versionan los nombres y las guías bilingües. Un movimiento nuevo se puede asociar a una ranura existente y hereda su categoría, nivel, impacto, desbloqueo y reglas de dosificación. Su guía se utiliza tanto en la sesión del plan como en Perfil 360. Este flujo no reemplaza el motor de seguridad ni modifica sus límites clínicos.
- **Avisos de bienestar.** Se versiona el texto bilingüe para nutrición, ejercicio y signos vitales. El ERP permite crear el borrador y Antares lee el aviso vigente por API. Si vence o se revoca y no queda otro firmado, solo esa familia de avisos pasa a revisión pendiente.

En ERP, usar **Configuración → Historial de parámetros del Motor 365 → Crear borrador de contenido**. El borrador y su comparación quedan disponibles para un revisor de su área. Los catálogos reciben parches JSON con referencia visible y los avisos se redactan con campos en español e inglés. Las operaciones de firma, publicación y revocación son las mismas de los parámetros.

El editor usa `GET /api/v1/erp/motor365/content/{tipo}/current` para leer una revisión base y `POST /api/v1/erp/motor365/content/{tipo}/drafts` para registrar `expectedVersion`, `reason` y `payload`. Los tipos son `food-catalog`, `exercise-catalog` y `legal-notices`. El catálogo de alimentos acepta `foods` y `alternatives`. El de ejercicios acepta `exercises` con definición, guía, descripción y `slotOf` para movimientos nuevos. Los avisos aceptan `notices` por superficie. El uso de la cuenta autenticada, el hash y la firma vigente se verifican en el servidor antes de publicar.

El plan conectado de Antares y Perfil 360 omiten únicamente el catálogo afectado. Los endpoints antiguos de plan anual y diario bajo `/v1` no permiten representar una respuesta parcial, así que devuelven bloqueo si un catálogo requerido no está disponible.

## Configuración

Los cambios están preparados sobre la API #54 y el ERP #28 de KAN-148 y Antares `dev`. Cada entorno configura `Motor365ContentReview:Enabled=true` para habilitar el flujo y bloquear la escritura directa `PUT /v1/engine/params`. Antes de habilitarlo, la referencia existente sigue operativa. Una vez hecha una publicación gobernada, deshabilitar la interfaz no reactiva el PUT legado ni permite servir revisiones vencidas o revocadas.

- El ERP exige el permiso global `Wellness.Parameters.Publish` para preparar y publicar, y `Wellness.Content.Approve` para firmar. El host aislado de pruebas representa estos permisos con los roles `clinical_admin` y `content_reviewer`. El mismo actor no puede crear y firmar, ni firmar y publicar la misma revisión.
- Cada entrada de `Motor365ContentReview:Matrix` contiene `Area`, `OrganizationId`, `ProfessionalTypeId`, `StateId` y `LicenseType`. No hay comodines ni entradas por defecto. El servidor verifica el empleado activo, la licencia, su jurisdicción y sus fechas con el reloj UTC. La fecha de fin de la aprobación es exclusiva.
- Las entradas de `playwright.kan149.config.cjs` son **ficticias**. Para un entorno real, configurar las entradas válidas para ese entorno y usar firmas reales. La revisión de contenido real sigue en [AWA-167](https://fyatech.atlassian.net/browse/AWA-167).
- El editor de [AWA-141](https://fyatech.atlassian.net/browse/AWA-141) guarda un borrador con `POST /api/v1/erp/motor365/parameters/drafts`, `params` (cambios parciales), `reason` y `expectedVersion`. La base es la última revisión publicada, aunque el plan esté sirviendo una anterior tras una revocación. Guardar no publica ni modifica el plan. El API también admite `params: {}` para renovar una firma sin cambiar valores clínicos ni reescribir el historial.

La vista previa de impacto calcula hoy y hasta siete días siguientes para un solo plan activo autorizado, sin publicar, guardar proyecciones ni cambiar puntos o historial. Usa el borrador exacto y la versión vigente para esa persona; el permiso de borradores no concede acceso a su Perfil 360. El resultado no representa el impacto en todos los planes.

## Ejecución local

Playwright usa Chromium, las interfaces reales del ERP y Antares, los controladores y repositorios del Motor 365 y PostgreSQL. El host de prueba firma JWT de actores ficticios y usa un reloj controlado. No se simulan las respuestas de publicación o del plan.

Desde este directorio, con dependencias instaladas en ambos clientes y una **base desechable nueva** para cada corrida:

```sh
export COP_KAN130_ERP_DIR=/ruta/absoluta/al/erp-kan149
export COP_KAN130_APP_DIR=/ruta/absoluta/a/antares-kan149
export COP_KAN131_TEST_DB_CONNECTION='Host=127.0.0.1;Port=55432;Database=copp_motor365_test_kan149;Username=postgres;Password=kan149_fixture'

docker run --rm -d --name copp-kan149-postgres -p 127.0.0.1:55432:5432 \
  -e POSTGRES_DB=copp_motor365_test_kan149 -e POSTGRES_PASSWORD=kan149_fixture postgres:17-alpine
docker exec copp-kan149-postgres pg_isready
npm ci
npx playwright install chromium
npm run test:kan149
docker stop copp-kan149-postgres
```

Si el SDK local devuelve `NETSDK1226` por falta de metadatos de poda, ejecutar con `AllowMissingPrunePackageData=true`.

## Evidencia

- **Rojo original.** El PUT sin firma devolvió HTTP 200. ERP y Antares consumieron la versión 2, y el objetivo de energía sintético cambió de 1880 a 2500 kcal. La segunda prueba falló en el endpoint de borradores, que aún no existía.
- **Verde.** Los dos casos de KAN-149 pasaron. El PUT legado no cambia el historial ni el plan. El ERP impide publicar el borrador pendiente, el API rechaza la jurisdicción incorrecta y la huella distinta, y el revisor autorizado firma en el ERP. El editor publica, el reintento no genera otra versión, y la revocación restaura la versión firmada anterior. Al vencer el último respaldo, el ERP deja de mostrar una revisión vigente, Antares muestra el aviso y Definición conserva la referencia.
- **Renovación.** El caso adicional falló primero con HTTP 422 al intentar renovar sin cambiar los parámetros. Tras permitir un borrador con la misma huella, pasaron de nuevo ambos recorridos E2E. Antares volvió a consumir el paquete con la nueva aprobación.
- **Catálogos y avisos.** El caso nuevo empezó en rojo con HTTP 404 al leer el catálogo real. En verde verificó que un alimento nuevo entra al menú generado y aparece en Antares, un movimiento nuevo llega al plan y a Perfil 360, y un aviso redactado en el ERP llega a Antares. Un firmante de otra área no autoriza el borrador. Al revocar alimentos o vencer los avisos, sólo se oculta el contenido afectado.
- **Controles finales.** Pasaron los tres recorridos KAN-149, los dos de KAN-148, los dos de KAN-150, 108 casos del backend enfocados en Motor 365 y dos pruebas de sincronización de Antares. El ERP pasó tipado, lint dirigido y traducciones. Antares compiló y EF no detectó cambios de modelo pendientes.
