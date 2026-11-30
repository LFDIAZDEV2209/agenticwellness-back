# Analítica del piloto v5.1

KAN-177 incorpora la ingesta de eventos wellness del §7.2. La API persiste el lote en PostgreSQL y ofrece un resumen agregado de activación y adherencia inicial para el piloto.

## Ingesta

`POST /api/v1/analytics/pilot/events/batch` requiere un JWT con audiencia `app` y un usuario válido. Acepta JSON de hasta 32 KiB con 1–50 eventos. Cada evento lleva un `eventId` UUID v4 aleatorio, `name`, `occurredAt` en UTC con sufijo `Z` y, cuando corresponde, `properties`.

```json
{
  "events": [
    {
      "eventId": "fdf16e76-08ff-4212-9f67-d0a28d909622",
      "name": "paso_completado",
      "occurredAt": "2026-11-30T16:10:05.250Z",
      "properties": { "paso": "vitals" }
    }
  ]
}
```

| Evento | Propiedades admitidas |
|---|---|
| `registro_iniciado`, `registro_completado`, `objetivo_elegido`, `plan_generado`, `protocolo_completado`, `cofre_abierto` | Omitir `properties` o enviar `{}`. |
| `bateria_pregunta_mostrada`, `bateria_completada`, `sync_apple_ok`, `sync_apple_error` | Omitir `properties` o enviar `{}`. |
| `sos_activado`, `racha_perdida`, `nivel_subido` | Omitir `properties` o enviar `{}`. |
| `paso_completado` | `paso`: `nutrition`, `exercise`, `hydration`, `sleep`, `fasting`, `supplements`, `mindfulness`, `vitals`. |
| `medicion_registrada` | `tipo`: `weight`, `waist`, `blood_pressure`, `heart_rate`, `glucose`, `spo2`, `temperature`, `body_fat`, `steps`, `sleep`. `origen`: `manual`, `apple_health`, `health_connect`, `ble`, `vita`. |
| `ia_consulta` | `modulo`: `wellness`, `nutrition`, `exercise`, `sleep`, `vitals`, `batteries`. |

La API valida campos, claves duplicadas, dimensiones y fecha (desde 2020 hasta cinco minutos por delante del reloj del servidor). Rechaza de forma atómica nombres, correos, teléfonos, documentos, direcciones y cualquier campo fuera del contrato. Los errores de validación llevan un código fijo. Para medir consultas IA, baterías, sincronización o SOS, se envía solamente el evento con las dimensiones de la tabla.

La API deriva `subject` del identificador autenticado con HMAC-SHA-256. Configurar `PilotAnalytics__PseudonymKey` con 32 bytes aleatorios codificados en Base64 desde el gestor de secretos. Mantener la misma clave en todas las réplicas y durante el piloto para conservar la correlación y deduplicación de reintentos. El UUID del usuario no se almacena en este módulo. Los eventos se mantienen en PostgreSQL propio. El resumen entrega únicamente conteos y tasas a administradores ERP.

Antes de desplegar, inyectar el mismo secreto en API y Auth y aplicar las migraciones de analítica. Solo `Production` exige la clave al arrancar. Todo entorno comprueba el formato si se configura una clave. Si en ejecución la clave falta o es inválida, la ingesta responde `503`.

## Cola móvil y reintentos

El contrato de entrega para el cliente es una cola local durable por sesión de onboarding o cuenta. El cliente genera el UUID al capturar el evento y conserva UUID y timestamp durante cada reintento. Vincula el inicio de registro en espera a la primera sesión autenticada del mismo flujo. Si se abandona el registro sin sesión autenticada, ese inicio queda fuera de la medición. El cliente debe evitar transferir eventos pendientes entre cuentas.

- `204` confirma el lote completo, incluidos los eventos ya recibidos. El cliente puede retirarlo de su cola.
- Ante desconexión, timeout, `429` o `5xx`, conservar el lote y aplicar backoff con jitter. Para `429`, respetar `Retry-After`.
- Ante `401`, renovar la sesión de la misma cuenta antes de volver a enviar.
- `400`, `403`, `413` y `415` requieren corregir el lote o la sesión antes de volver a enviar. Puede dividirse un lote sobredimensionado conservando cada UUID y timestamp.
- El límite es de 10 solicitudes por minuto por identidad y réplica. `503` también indica que la clave de seudonimización falta o es inválida.

KAN-177 entrega el contrato y la recepción del backend. La captura de los eventos, la persistencia local de la cola, los reintentos y la confirmación end-to-end desde un dispositivo corresponden a la integración móvil.

## Dashboard mínimo

`GET /api/v1/analytics/pilot/summary?days=30` requiere un JWT `erp` con rol `Admin`. Devuelve los días UTC incluidos, cuatro conteos y las tasas de activación y adherencia inicial. `days` admite 1–30. Consultar las [definiciones e índices](analytics.md).

`days=1` cubre el día calendario UTC actual. El resumen atribuye cada evento confirmado a su fecha `occurredAt`, incluida la tolerancia de reloj de la ingesta. Un `plan_generado` por sí solo dentro de la ventana ya incrementa `counts.planGenerated` para ese seudónimo.
