# Agentic Wellness · Piloto de Vita v1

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
