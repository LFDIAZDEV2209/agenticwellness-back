# Persistencia y métricas del piloto

## Almacenamiento

La migración `AddPilotAnalyticsEvents` del `AppDbContext` crea `analytics.pilot_events`. Aplicarla mediante el job de migraciones de la API. Otorga al rol existente `app_user` acceso al esquema y permisos de lectura e inserción en la tabla. El paso de reversión elimina la tabla y sus eventos. La tabla guarda el seudónimo HMAC, UUID aleatorio del evento, instante UTC, tipo de evento y las dimensiones de catálogo. El backend no persiste el cuerpo JSON ni conserva vínculos directos a cuentas, pacientes o expedientes.

| Índice B-tree | Columnas | Propósito |
|---|---|---|
| `PK_pilot_events` | `subject, event_id, occurred_at` | Identidad del evento. Un único `INSERT … ON CONFLICT DO NOTHING` confirma todo el lote y deduplica envíos repetidos o concurrentes en todas las réplicas. |
| `ix_pilot_events_occurred_at` | `occurred_at` | Filtra el intervalo temporal del resumen. En tablas pequeñas PostgreSQL puede preferir un recorrido secuencial. |

La hora se normaliza a microsegundos. La primera fila confirmada para una clave es la que queda almacenada. Cambiar el UUID o el instante al reintentar crea otro evento. Varias ocurrencias legítimas del mismo tipo usan UUID distintos.

## Borrado y retención

Auth ejecuta `AccountPurgeService` al arrancar y cada seis horas. El job elimina eventos cuyo `occurred_at` supera 90 días de antigüedad. Las entregas tardías que ya superan ese plazo se eliminan en el siguiente ciclo.

Al purgar una cuenta global tras su plazo de baja, Auth deriva el mismo `subject` que la API y borra todos sus eventos en la transacción que marca la cuenta como purgada. La baja que suspende solo el acceso a una aplicación sigue el flujo existente y los eventos quedan sujetos al TTL. La migración `GrantPilotAnalyticsDelete` concede a `app_user` el permiso de borrado.

Configurar la misma clave de seudonimización en API y Auth. Conservarla mientras queden eventos derivados de ella. Si falta una clave válida en Auth y quedan eventos vigentes, el job deja pendiente la purga de cuentas y reintenta en el siguiente ciclo. La limpieza por antigüedad sigue ejecutándose.

## Métricas

La consulta filtra por fecha de ocurrencia y agrupa por seudónimo. Los días UTC `from` y `to` son inclusivos. La ventana empieza a las 00:00 de `from` y termina justo antes de las 00:00 del día siguiente a `to`. Por ejemplo, `days=1` cubre el día UTC actual.

Un evento confirmado aparece de inmediato si su `occurredAt` cae en la ventana, incluso cuando el reloj del cliente va hasta cinco minutos por delante del de la ingesta. Si ese instante cae en el siguiente día UTC, aparecerá en el resumen cuando la ventana incluya esa fecha. Las entregas offline conservan su fecha de ocurrencia.

El denominador incluye un evento inicial por sí solo. Por ejemplo, un `plan_generado` confirmado dentro de la ventana aporta 1 a `counts.planGenerated` aunque falten otros eventos del mismo seudónimo. Un numerador requiere su evento inicial en la misma ventana y una finalización en el mismo instante o posterior.

| Métrica | Numerador | Denominador |
|---|---|---|
| Activación | Usuarios con `registro_completado` después de su primer `registro_iniciado` de la ventana o en ese mismo instante. | Usuarios con `registro_iniciado`. |
| Adherencia inicial | Usuarios con `protocolo_completado` después de su primer `plan_generado` de la ventana o en ese mismo instante. | Usuarios con `plan_generado`. |

Cada usuario cuenta una vez por indicador. Las tasas son fracciones entre 0 y 1, redondeadas a cuatro decimales, con `null` si el denominador es cero. La métrica de activación describe los inicios vinculados a una sesión y recibidos por la API. La adherencia inicial mide haber completado al menos un protocolo en la ventana.

La definición de la activación del registro completo queda pendiente de Producto. Los abandonos antes de obtener una sesión quedan fuera del denominador, por lo que la tasa puede acercarse al 100 % si la sesión suele coincidir con completar el registro. Hasta que se resuelva, el valor representa solo la conversión de los inicios vinculados a una sesión.

## Decisión de preagregación

Program Progress usa el patrón CQRS para series diarias y métricas de cohortes. Para el piloto, el resumen es de bajo tráfico, restringido a administradores, a cuatro tipos de evento y a 30 días. Una sola consulta indexable devuelve los cuatro conteos. Lee directamente las filas confirmadas, incluidas las entregas offline tardías con fecha dentro de la ventana.

Se evaluó la preagregación y se difiere para este piloto. Los conteos diarios por evento no permiten sumar usuarios únicos ni preservar el orden de inicio y finalización durante varios días. Un rollup para una futura carga mayor tendría que conservar hitos por seudónimo y permitir reprocesamiento idempotente de entregas tardías.
