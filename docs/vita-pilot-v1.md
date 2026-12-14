# Agentic Wellness · Piloto de Vita v1

La fuente única es docs/contracts/vita-pilot-v1.schema.json. Tras editar, ejecutar desde backend
`node scripts/sync-vita-catalog.mjs --ai ../ai-service --app ../antares-paciente`.
Versionar los dos derivados y ejecutar el mismo comando con --check para probar paridad.
La aplicación .NET carga el esquema embebido. Cada adaptador valida su catálogo antes de operar.

Entrega preferente por POST /api/v1/vita/me/pilot/events con JWT, sessionId, operation events y revision.
SSE de un evento por suscripción, con latido a los 20 segundos y reconexión usando el cursor.
Valkey publica solo la revisión en la transacción de estado. El servidor comprueba de nuevo el
consentimiento tras esperar. read se reserva para fallos del transporte. El tiempo desde publicación
hasta ready o mounted se mide en el servidor. Para separar latencia humana, utilizar el primer
acuse de cada paso y desglosar los pasos posteriores a una decisión. No enviar métricas con el contenido.

La app autenticada usa POST /api/v1/vita/me/pilot con sessionId de la llamada, operation, revision y screen. start parte de 0. read responde 204 si no hay revisión más reciente. screen actualiza solo en reposo. ready acredita que se montó el resumen y mounted acredita la vista, comprobando además el recibo en servidor si es una captura. cancel invalida la revisión y retira los pasos. Un conflicto exige releer sin reproducir el plan automáticamente.

El runtime usa POST /api/v1/internal/vita/pilot/context y /publish con autenticación interna y userId del turno. La publicación exige la revisión exacta anterior. No enviar estas rutas al proveedor. La sesión permanece cinco minutos en Valkey protegida por Data Protection con anillo compartido. No hay sustituto en memoria. Se requieren Vita:InternalEnabled, Vita:CaptureEnabled, Vita:PilotEnabled y VITA_PILOT_ENABLED en AI, además del cliente habilitado. Desactivar el piloto conserva v2.

Optativo. Con Vita:PilotEnabled apagado, sin consentimiento o sin negociación se mantiene v2 y se ignoran planes. Los pasos son intenciones, no clics. F1 permite navigate de destino cerrado o capture_proposal v2 y hasta cinco pasos en orden de lista, sin saltos. Los controles del piloto solo despliegan la propuesta recibida. Ninguna acción tipada autoriza guardar.

Ejemplo de plan sintético. La revisión es monotónica por sesión. El índice de lista identifica el paso en esa revisión.

```json
{"planVersion":1,"revision":7,"steps":[
 {"type":"capture_proposal","kind":"record_meal","proposalId":"opaque","resumen":"Comida estimada","campos":{"mealCode":"des","calories":320},"expiresAt":"2026-12-15T10:00:00Z","requiresAdditionalConfirmation":false},
 {"type":"navigate","destination":"wellness-exercise"}
]}
```

Rechazar el plan completo si tiene pasos desconocidos, faltantes, adicionales no permitidos o vencidos. El cliente acredita montaje en primer plano y vigencia del contexto antes de avanzar. Un rechazo o interrupción detiene la secuencia. Cada escritura exige la decisión individual del titular y otra ante datos inusuales. El orden no implica una confirmación colectiva. SOS siempre suspende el plan.

POST /api/v1/vita/me/capture/receipt con JWT app y cuerpo {"proposalId":"opaque"} concilia el botón y la voz sin repetir la mutación. 200 devuelve el recibo original, 204 sigue sin comprobarse, 403 deniega y 409 indica conflicto. La consulta admite cinco minutos adicionales desde la expiración, sin extender la confirmación. No poner el cuerpo en logs, URLs ni almacenamiento local. Sin acuse no avanzar. El recibo canónico sigue en la transacción de captura.
