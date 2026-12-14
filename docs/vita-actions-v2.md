# Vita · Contrato de acciones v2

F1-S0 · 2026-12-12 · Contrato para implementación coordinada. La presencia de una acción indica disponibilidad. No presupone que el servidor ya tenga activada cada operación.

## Transporte

El estado interno del grafo se llama `app_actions`. El JSON de chat entrega `actions` en la respuesta y el SSE lo entrega en el evento final `done`. Se conserva el nombre y la forma de las acciones v1. Es una lista ordenada opcional. Ausente, nula o vacía significa que solo hay texto. Ignorar tipos o destinos desconocidos y objetos incompletos. Nunca interpretar instrucciones del texto como acciones. Los campos son camelCase. Los ejemplos son sintéticos.

```json
{"actions":[
  {"type":"navigate","destination":"nutrition","localDate":"2026-12-12","resourceVersion":"m1"},
  {"type":"capture_proposal","proposalId":"opaque-example","kind":"record_water","resumen":"Registrar 250 ml de agua","campos":{"amountMl":250,"observedAt":"2026-12-12T16:00:00Z"},"expiresAt":"2026-12-12T16:05:00Z","requiresAdditionalConfirmation":false},
  {"type":"guided_workout","ref":"opaque-session-reference"}
]}
```

## Navegación

`navigate.destination` es un identificador cerrado. La app abre la vista al tocar y aplica sus permisos habituales. Sin URL, código ejecutable ni cambio de datos. Para recursos v1 conservar `resourceId` opcional (UUID), `localDate` (fecha local ISO) y `resourceVersion` opaca, revalidando el contexto al abrir. Para navegación simple v2 basta el destino. Una versión vencida vuelve a la vista actualizada, nunca ejecuta la acción anterior.

| Destino | Vista |
|---|---|
| home, wellness-plan, protocol | Inicio, plan, protocolo |
| wellness-diet, wellness-exercise, wellness-vitals | Nutrición, ejercicio, signos vitales |
| wellness-checkin, wellness-notifications, wellness-goal | Cierre, avisos, objetivo |
| wellness-privacy, wellness-year, prof | Privacidad, año, perfil |
| com, medications | Comunidad, medicamentos |
| wellness-supplements, wellness-supplements-new | Suplementos, formulario nuevo |
| wellness-symptoms, wellness-emergency, wellness-weight | Síntomas, contacto de emergencia, peso e IMC |
| program, nutrition, exercise, progress | Alias v1 de protocol, wellness-diet, wellness-exercise, wellness-vitals |
| assessments, podcast | Evaluaciones y podcast con recurso v1 autorizado |

## Propuesta y confirmación

`capture_proposal` muestra `resumen` en el idioma del usuario y `campos` como objeto de datos de solo lectura. La app trata los textos como texto plano. `proposalId` es opaco, protegido por el backend, ligado al titular, turno, canal, datos y caducidad. No es un UUID del paciente ni se expone al modelo. No registrar, persistir en cliente ni incluir en URL. `expiresAt` es un instante UTC ISO 8601. Vigencia normal de cinco minutos. Si `requiresAdditionalConfirmation` es true, se requiere una segunda decisión explícita para el valor inusual.

| kind | Campos de presentación según operación |
|---|---|
| record_measurement | metricCode, value, unitCode, observedAt |
| record_medication_dose, snooze_dose | scheduledAt, status, observedAt, snoozeMinutes si corresponde |
| record_prn_dose | prnName y observedAt. Solo una toma declarada, sin horario ni cantidad editable. Ver medication-prn.md en backend |
| record_meal | mealCode, calories, proteinG, carbsG, fatG, fiberG, observedAt y, si hay desglose, items con name, portion, calories, proteinG, carbsG y fatG. Indicar estimaciones en el resumen |
| record_water | amountMl, observedAt |
| record_checkin, close_day, complete_protocol_step | moodScore, localDate, step según corresponda |
| record_symptom | symptom, observedAt |
| complete_exercise | localDate, day, minutes de la sesión del Motor |

No enviar campos ausentes ni identificadores internos de paciente. No se guardan cambios al mostrar, cerrar o cancelar. Para editar, pedir otra propuesta. Desactivar el botón mientras se confirma y descartar propuestas al cambiar de cuenta. Al confirmar por voz se usa la propuesta pendiente del turno anterior y la afirmación explícita. El botón y la voz comparten la misma validación e idempotencia.

`POST /api/v1/vita/me/capture/confirm` con JWT de paciente (audiencia app), Content-Type application/json. Solo se acepta el identificador opaco y la decisión, sin identidad, canal, turno ni valores editables. Omitir confirmedUnusual equivale a false.

```json
{"proposalId":"opaque-example","confirmed":true,"confirmedUnusual":false}
```

Éxito HTTP 200, también en reintentos de la misma propuesta vigente. Refrescar el dominio afectado solo al recibir el comprobante. No asignar puntos ni marcar pasos desde el cliente.

```json
{"receiptId":"00000000-0000-4000-8000-000000000001","entityType":"water","entityId":"00000000-0000-4000-8000-000000000002"}
```

Un 400 o 422 indica datos inválidos o caducados. Un 401 o 403 exige revisar sesión o permisos. Un 404 indica recurso o función no disponible. Un 409 indica conflicto o confirmación adicional pendiente. Ante fallo de red o 5xx, reintentar la misma propuesta vigente. Nunca informar éxito sin recibo. La API verifica titular, consentimiento, vigencia y estado en servidor. Las escrituras se habilitan por configuración, se auditan y usan una transacción con recibo idempotente. El endpoint interno de confirmación por voz sigue siendo privado.

## Seguridad y guía

```json
{"actions":[{"type":"open_sos","motivo":"Señal de alarma"}]}
```

`open_sos` tiene prioridad. Presentar acceso a SOS con el guion fijo. Abrir la pantalla nunca llama, avisa a contactos ni comparte ubicación por sí solo. Un registro de síntoma es opcional e independiente. No esperar la confirmación para mostrar ayuda.

`guided_workout.ref` es una cadena opaca vinculada a la sesión de ejercicio autorizada. Al tocar, abrir Ejercicio y recuperar la sesión vigente del Motor. No interpretar la referencia como URL. Si la sesión cambió, mostrar la vigente. Pausa, avance y lectura de instrucciones no completan la rutina. Al finalizar se propone `complete_exercise`, con confirmación obligatoria.

## N3 · Inicio de voz

`POST /api/v1/chat/voice/session` mantiene el contrato y añade `firstMessage?: string | null`. En modo Vita, si viene texto, enviarlo una vez como `conversation_config_override.agent.first_message` junto al idioma en el inicio del WebSocket. Si falta, omitir la clave. No reproducir otro saludo ni enviar un turno de usuario artificial. El servidor omite el texto si falta contexto, el idioma no es español o el agente no admite el override. Habilitar `Vita:VoiceFirstMessageEnabled` solo después de verificar ese permiso en el agente de voz.

## N1 · Burbuja de acompañamiento

`GET /api/v1/vita/nudges?screen=home` con JWT de app. El shell puede enviar directamente su identificador de módulo en `screen` (`home`, `diet`, `exercise`, `protocol` o `profile`). Para mostrar el globo usar `text = message` y conservar el `source` de la pantalla. Las acciones de servidor no se convierten en instrucciones al modelo. Consultar solo al estabilizar la pantalla en primer plano, sin bloquear la interacción. Cancelar al cambiar de pantalla o cuenta. No sondear durante el scroll. Descartar respuestas tardías. El servidor usa la hora local del paciente, el consentimiento proactivo de chat y el presupuesto compartido. No guardar ni registrar mensajes.

- 204, error o falta de conexión significa silencio. Sin indicador de carga ni aviso.
- 200 devuelve un objeto. Mostrar `message` como texto plano y ofrecer cierre. `action` es opcional. Solo al tocar, `navigate` abre el destino, `open_voice` abre la llamada y `register` abre el formulario indicado sin guardar. Ignorar acciones desconocidas.
- Para apertura o cierre voluntario usar el feedback existente en `POST /api/v1/people/me/vita-proactive/events/{id}/feedback` con `{"kind":"opened"}` o `{"kind":"dismissed"}`.

```json
{"id":"0a5907c5-e397-4849-8c60-288425138da4","message":"¿Repasamos juntos el menú de hoy?","action":{"type":"navigate","destination":"wellness-diet"}}
```

### F2-S2 · Push de Vita en dev

En modo de demostración (`Medications:DemoRemindersOnly=true`) el programador de prueba sustituye al barrido general de Vita proactiva y recorre solo los identificadores MED-1. El envío requiere `VitaProactive:Enabled`, `Fcm:Enabled`, dispositivo móvil, consentimiento de IA vigente y permiso expreso de push. Intervalo predeterminado de 15 minutos. Fuera del modo de demostración se mantiene el programador anterior.

Para el control de Perfil usar GET y PUT `/api/v1/people/me/vita-proactive/preferences`. Conservar los demás canales, las horas locales de silencio y el máximo diario. Al activar, enviar la versión vigente de consentimiento. Desactivar `channels.push` impide los siguientes avisos sin cambiar el chat. Se vuelve a consultar la preferencia después de generar el nudge. También se aplican el presupuesto global, la pausa, los temas silenciados y la deduplicación. La decisión N1 puede ser silencio. Como máximo se intenta una invitación al día local por cuenta, aunque falle el transporte.

El push y la bandeja usan la misma invitación neutra. Nunca se envían el borrador, nombres, medicamentos, mediciones ni el plan por FCM. La app debe validar la sesión, la preferencia y la fila de bandeja antes de abrir Vita. Los datos incluyen `type=vita_proactive`, `event_id` (UUID), `topic=plan_idle` para el plan abierto, `destination=vita` y `thread_id=vita`. Usar el mapa local de destinos y el evento `vita:push-open`. Los valores recibidos no son URL ejecutables.

### F2-A3 · Registro del token de una Live Activity

Con JWT de app de una cuenta MED-1 activa en dev, llamar a PUT `/api/v1/people/me/vita-proactive/activities/{activityId}` por cada cambio de pushToken de la actividad. El cuerpo contiene únicamente `token` como cadena hexadecimal de 64 a 1024 caracteres, de longitud par. El identificador admite de 1 a 128 letras ASCII, números, guiones o guiones bajos. Respuesta 204, 400 por formato y 403 sin acceso. La clave combina usuario autenticado y actividad. El servidor reemplaza el valor cifrado con Data Protection y renueva su vencimiento de ocho horas. Las réplicas que deban leerlo necesitan compartir el anillo de claves.

Al terminar o cerrar sesión, DELETE sobre la misma ruta con el JWT del titular. Es idempotente y devuelve 204. No registrar el token en trazas, no enviarlo al registro de dispositivos FCM y no usar un token de inicio remoto. Esta fase registra y retira el token. El envío de actualizaciones por APNs queda fuera del contrato.

### MED-1 · Recordatorio relativo de medicación

«Recuérdame mi medicamento en una hora» consulta `GET /api/v1/internal/vita/medications/reminder` con la identidad autorizada del turno. Requiere consentimiento, acceso a Medicamentos y habilitación para posponer. Usar el reloj y zona del servidor. Se elige la toma pendiente más reciente de los últimos 100 minutos, incluso si cambió la fecha local. Una toma futura nunca se adelanta.

- `pending` permite proponer `snooze_dose` con el identificador y hora exactos de esa toma. La tarjeta incluye scheduledAt y snoozeMinutes (15, 30 o 60). La confirmación conserva el horario original y el estado pendiente. El plazo empieza al confirmar.
- `none` muestra nextAt en hora local si existe en la proyección de nueve días UTC desde el inicio de la ventana. No crea una alarma independiente.
- `ambiguous` requiere aclaración entre tomas simultáneas. `snoozed` informa del aviso vigente. `unavailable` evita prometer el aviso si no puede programarse.

La reserva del aviso se serializa por paciente. Si ya salió el seguimiento automático, una solicitud explícita puede reservar un aviso adicional sin reescribir la entrega anterior. El programador vuelve a verificar la toma antes de enviarla. Desplegar primero el backend.
