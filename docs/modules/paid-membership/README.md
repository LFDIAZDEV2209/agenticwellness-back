# Membresía web de demostración

[AWA-109](https://fyatech.atlassian.net/browse/AWA-109) cubre el inicio
del recorrido de bienestar después del pago. El checkout conectado se activa
explícitamente en Development con un buzón SMTP local, o en un Staging aislado
con SMTP real y destinatarios de prueba autorizados. La interfaz muestra el
modo demo y usa solo datos de tarjeta sintéticos, sin transmitirlos ni
guardarlos. El modo local del sitio sin backend sigue siendo una
simulación independiente y no solicita ningún correo.

## Ciclo y acceso

| Acción de prueba | Efecto en Auth |
| --- | --- |
| Iniciar prueba | Registra una referencia con siete días sintéticos, sin cobro, correo ni acceso premium. |
| Confirmar pago | Activa un período mensual o anual, registra el importe del plan y encola un solo correo de bienvenida. |
| Renovar | Extiende un período desde el fin vigente o desde ahora si ya venció. No crea otra cuenta ni otro flujo de onboarding. |
| Vencer | Cierra el período con efecto inmediato. La API también compara la fecha UTC en cada petición aunque no haya llegado un evento. |
| Cancelar | Cierra el período con efecto inmediato en la simulación. Otro evento no reactiva la misma referencia cancelada. |

El correo lleva el identificador de activación original. El alta o la
vinculación existente registra su `LinkedUserId` en la misma referencia. Los
endpoints de generación del flujo de bienestar exigen una membresía vigente,
la identidad App y los consentimientos actuales. La pérdida de vigencia no
borra respuestas ni planes. Una renovación devuelve el acceso al mismo plan.
Este control no redefine permisos de otras funciones de la app.

## Idempotencia y conciliación sintética

- El checkout conserva el `paymentId` y la clave de esa compra en su sesión.
  Auth guarda solo el hash de la clave. Un comprobante leído por referencia
  no entrega la clave ni permite cambiar el estado.
- La confirmación inicial conserva el primer registro y la cola de correo en
  una sola escritura. Un evento posterior lleva `paymentId`, `eventId`,
  `expectedRevision` y el tipo. Auth bloquea la fila de esa compra, aplica
  el cambio y registra el evento en la misma transacción.
- Repetir exactamente un evento devuelve la vista actual sin extender ni
  cobrar dos veces. Una revisión vieja o un evento reutilizado para otra
  operación devuelve 409. Una clave ajena no da acceso.
- `auth."PaidActivations"` guarda el recibo inicial, el estado y el enlace a
  la cuenta. `auth."PaidMembershipDemoEvents"` guarda eventos por referencia
  y revisión. Para conciliar una compra sintética se suma el recibo inicial
  si hubo confirmación directa, más los eventos `activate` o `renew`. En
  una prueba que pasa a paga, el primer importe está registrado como
  `activate` y no se suma otra vez como recibo inicial. Nunca son cargos reales.

## Consulta de trazabilidad en ERP

[AWA-182](https://fyatech.atlassian.net/browse/AWA-182) expone lecturas
sin caché bajo `/api/auth/erp/subscriptions`, solo para una sesión con
audiencia ERP y permiso `System.AdminSettings`. Todos los registros se
identifican como `simulated`. No existe cobro ni integración de pagos reales.

- `GET /api/auth/erp/subscriptions` busca (`q`) por referencia de soporte
  (`AW-100000`), UUID de pago, nombre de contacto o correo. Si un
  registro anterior no tiene nombre de contacto, usa el de la cuenta
  vinculada cuando existe. También
  filtra por estado (`trial`, `active`, `expired`, `canceled`) y por fechas
  de confirmación UTC (`from`, `to`, ambas inclusivas, `YYYY-MM-DD`).
  Ordena por confirmación y referencia descendentes. `page` empieza en 1
  y `pageSize` admite de 1 a 100, por defecto 25.
- `GET /api/auth/erp/subscriptions/{paymentId}` devuelve el recibo, el estado
  de vinculación y la secuencia cronológica de eventos de membresía y correo.
  Un identificador inexistente devuelve 404. La lectura no altera la
  suscripción ni expone claves, enlaces de activación o datos de tarjeta.
  `canDelete` indica si la simulación no tiene cuenta vinculada ni se ha canjeado.
- `DELETE /api/auth/erp/subscriptions/{paymentId}` requiere el mismo permiso ERP.
  Elimina lógicamente una simulación elegible (`204`), la oculta del listado
  e invalida sus enlaces y códigos sin borrar usuarios. Devuelve `404` para
  registros inexistentes o eliminados y `409` si el registro ya se vinculó o canjeó.
  Se conserva la trazabilidad y se anula el correo pendiente. El correo queda
  disponible para una compra nueva solo si no tiene otra membresía vigente ni
  una cuenta existente.
- Cada resultado SMTP observado se guarda en
  `auth."PaidActivationEmailAttempts"` con referencia, revisión, intento,
  fecha y estado. `accepted` significa que el relay aceptó el mensaje,
  **no** que llegó al buzón final. La revisión vigente indica si quedó
  pendiente, se reintentará, falló o se omitió. Los envíos anteriores sin
  resultado registrado se muestran como `unknown`, no como entregados.
- `POST /api/auth/erp/subscriptions/{paymentId}/resend-email` usa los
  mismos permisos ERP y no recibe un destinatario. Reencola el correo
  guardado de una membresía activa no vinculada y emite un enlace nuevo
  con la misma referencia de soporte. `202` significa en cola, no
  entregado. `409` indica que existe un envío pendiente, una activación
  en curso, la membresía no está activa o que ya no es elegible.
  No se requiere migración para el reenvío.

Las fechas y búsquedas parciales se evalúan en PostgreSQL sobre el conjunto
de pruebas, sin un índice de texto nuevo. El detalle y la lectura del último
intento usan la clave por referencia y revisión.

## Checkout público de demostración

`POST /api/auth/paid-activation/demo/confirm-public` usa los mismos
registros y el mismo trabajador SMTP que la prueba privada. Se habilita
con `PaidActivationDemo__PublicCheckoutEnabled=true` junto con la
configuración de SMTP y bienvenida de demostración. Requiere el origen
web configurado y aplica límites por IP y destinatario. La ventana y
el código de la prueba privada no cambian. Desactiva el flag público
cuando dejen de ofrecerse suscripciones simuladas en la web.

[AWA-190](https://fyatech.atlassian.net/browse/AWA-190) añade
verificación de correo antes de la confirmación pública. Bajo el mismo
prefijo, `POST checkout/start` envía un enlace genérico con prueba de corta
duración en el fragmento. `POST checkout/status` requiere esa prueba y
devuelve `eligible`, `active_membership` o `activation_pending` sin exponer
el identificador de otra compra. `POST checkout/recover` envía instrucciones
de acceso o reencola la activación de la misma referencia.

En el flujo con enlace, `confirm-public` requiere `verificationToken` para el correo de compra.
La comprobación de membresía se repite bajo un bloqueo de PostgreSQL por
correo normalizado. Una confirmación distinta con membresía vigente se
rechaza con 409. Repetir la misma referencia, correo, plan y clave devuelve
el mismo recibo. El checkout privado de pruebas conserva su contrato.

La variante que usa el formulario clásico llama a `POST checkout/availability`
con el correo. La respuesta `inUse: true` es idéntica para una cuenta existente
o una compra vigente. No envía correos ni devuelve información de la cuenta o
de la compra. Para un correo disponible devuelve `availabilityToken`, que se
usa en `confirm-public` en lugar de `verificationToken`. En esta variante, Auth
vuelve a comprobar tanto la cuenta como la compra antes de registrar el pago.
Una compra concurrente devuelve `checkout_email_in_use`. La prueba de
disponibilidad solo sirve para confirmar una compra simulada, no para consultar
el estado ni recuperar el acceso. La vinculación sigue requiriendo la
invitación enviada al correo.

La protección cubre la compra simulada. No hay proveedor externo, orden
pendiente de cobro ni captura monetaria en este flujo. Para habilitar
pagos reales, la creación y conciliación de la operación del proveedor
deben usar el mismo control de elegibilidad e idempotencia. Desplegar el
servidor junto con la versión web que envía el nuevo comprobante.

La prueba `tests/CoppAddresd.Auth.E2EHost/checkout-guard.mjs` usa Auth,
PostgreSQL y Mailpit aislados. Configura `COP_CHECKOUT_QA_AUTH`,
`COP_CHECKOUT_QA_ORIGIN` y `COP_CHECKOUT_QA_MAILPIT` con URLs en loopback.

La página confirma que solicitó un correo, no que se entregó. La
confirmación y el correo comparten la referencia de soporte única
guardada en `auth."PaidActivations"."SupportReference"`. PostgreSQL
asigna la referencia tanto a compras nuevas como a las existentes
durante la migración. El reintento no cambia la referencia.
El ERP
muestra el estado `simulated`, el plan, el importe de prueba, correo,
fechas, vínculo de cuenta, actividad de la suscripción y resultados SMTP.
Se guarda el nombre de contacto enviado con el checkout, separado del
nombre del titular de la tarjeta. No se guardan ni se envían datos de
tarjeta, incluido el nombre del titular, número, vencimiento y CVC.

## Registro manual desde la app

`confirm-public` con la comprobación de disponibilidad muestra un código
privado de ocho caracteres (formato `XXXX-XXXX`) por 48 horas, separado de la
referencia de soporte. El código viene de la clave aleatoria del checkout, por
lo que un reintento autorizado devuelve el mismo código. El pago conserva solo
un hash protegido con el anillo de claves del servicio y la fecha de vencimiento.
El comprobante también permite continuar en la app con el enlace vigente.

`POST /api/auth/paid-activation/demo/app/check-activation` recibe el correo
ingresado en «Activa tu cuenta». Distingue cuenta registrada, ausencia de
membresía activa pagada y compra no vinculada; solo informa si se puede usar un
código, nunca lo devuelve ni envía correo. `complete-manual` verifica el
código y crea la cuenta en la misma transacción que vincula el pago y limpia
los dos campos del código. La comprobación y el alta tienen límites por IP y
por correo. La referencia de soporte por sí sola no sirve como comprobante.
El código prueba la compra, no el acceso a la bandeja de correo. El flujo
anterior del enlace de bienvenida sigue disponible para compras sin código.

### Confirmación del buzón después del alta (AWA-110)

El alta con código o enlace del comprobante deja el correo sin confirmar.
La transacción de alta conserva el vínculo y encola otra revisión del
correo de bienvenida. Al abrir el enlace recibido en ese buzón, la app
reutiliza `prepare-account` y su flujo de inicio de sesión existente. El
ticket resultante solo puede canjearse en `/app/redeem` por la misma cuenta
vinculada con sesión de app vigente. No se vuelve a crear la cuenta, el
perfil ni el vínculo. Los enlaces ya consumidos o de una revisión pasada
no se aceptan, y el código o enlace del checkout nunca sustituyen al correo.

Un operador autorizado de ERP puede usar
`POST /api/auth/erp/subscriptions/{paymentId}/resend-email` para enviar una
revisión nueva a la dirección original si sigue siendo el correo no confirmado
de la cuenta vinculada y activa. No se cambia el destinatario ni se reabre
el canje del pago. El reenvío público no habilita esta operación para cuentas
vinculadas. El restablecimiento de contraseña requiere el correo confirmado.

## Pagos reales con Whop

Cambio OpenSpec `pasarela-whop`. La web monta el checkout embebido de Whop
(`@whop/elements-react`). Auth crea la orden y el checkout, y solo activa la
membresía cuando relee el pago en la API de Whop. El navegador, el retorno y
`onComplete` nunca activan nada: solo indican cuándo consultar el estado.

### Flujo

1. `POST /api/auth/paid-activation/checkout/orders` crea una `PaidCheckoutOrder`
   `pending` (idempotente por `orderId` y clave de compra) y un
   `checkout_configuration` con `metadata.order_id` y, en https, una
   `redirect_url` a `/membresia` o `/membership`.
2. El comprador paga dentro del iframe. Si hay un paso externo (3DS, PayPal),
   Whop vuelve a la `redirect_url` y la web retoma la orden desde
   `sessionStorage`.
3. Hay dos caminos que pueden activar, y ambos releen el pago:
   - el webhook `POST /api/auth/webhooks/whop`, con firma HMAC verificada y
     encolado en `PaymentWebhookEvents`;
   - la conciliación de `WhopSyncWorker`: cada 30 s revisa las órdenes de
     menos de 1 h y cada 30 min las de menos de 7 días.
4. La activación compara variante, subtotal sin impuestos, moneda, reembolso y
   membresía. Si no cuadran, la orden queda en `review` y no se activa.
5. `GET .../orders/{id}/status` devuelve `pending`, `review` o `paid` (con la
   referencia AW-… y el enlace de activación).

Las renovaciones, cancelaciones, vencimientos y reembolsos totales llegan por
webhook y por la conciliación diaria de membresías. La activación vence en
`CurrentPeriodEnd` + 7 días de gracia, salvo que la cancelación se haya pedido
para el final del periodo. Los impuestos los calcula Whop según la ubicación
del comprador: `AmountCents` guarda el total cobrado.

### Configuración

| Dónde | Clave | Valor |
| --- | --- | --- |
| GitHub vars (backend) | `WHOP_SECRET_ARN` | ARN completo de `cooppadresd/auth-whop` (JSON `api_key`, `webhook_secret`). Vacío = sin Whop. |
| | `WHOP_ENABLED` | `true` vende; `false` para las compras nuevas (sigue conciliando). |
| | `WHOP_ENVIRONMENT` | `sandbox` o `production`. |
| | `WHOP_ACCOUNT_ID`, `WHOP_MONTHLY_VARIANT_ID`, `WHOP_ANNUAL_VARIANT_ID` | `biz_…` y dos `plan_…` distintos. |
| GitHub vars (web) | `WHOP_ENVIRONMENT` | Igual que en el backend. Vacío = pago simulado. |

`scripts/ecs-auth-whop.jq` (con pruebas en `tests/scripts/test_ecs_auth_whop.py`)
aplica estas variables solo al stack `agenticwellness`. El stack de dev las
descarta (`ecs-dev-stack-overlay.mjs`): dev nunca cobra ni concilia. El
despliegue se niega a quitar Whop de una task que ya lo usa: dejarlo de
configurar en silencio rompería las renovaciones vivas.

Auth no arranca con Whop activo si falta `PaidActivationDemo:WebBaseUrl`
o el envío de correo real.

### Operación

- **Encender:** crear el secret, el webhook en Whop
  (`https://<dominio web>/api/auth/webhooks/whop`, eventos `payment.succeeded`,
  `payment.failed`, `payment.requires_action`, `membership.activated` y
  `membership.updated`) y las variables. Después, desplegar el backend y la web.
- **Parar las ventas:** `WHOP_ENABLED=false` en el backend y
  `WHOP_ENVIRONMENT` vacío en la web, y redesplegar. Las suscripciones vivas
  siguen sincronizándose.
- **Rotar claves:** actualizar el JSON del secret y forzar un nuevo despliegue
  de Auth. Las tareas leen el secret al arrancar.
- **Órdenes en `review`:** contrastar el pago en el panel de Whop con
  `SELECT "OrderId","Email","Status","ProviderPaymentId" FROM auth."PaidCheckoutOrders" WHERE "Status" = 'review';`
  y resolver con reembolso o activación manual. Ningún proceso las reintenta.
- **Avisos fallidos:** `PaymentWebhookEvents` guarda los intentos y el último
  error. Tras 12 intentos con backoff, el aviso se abandona y la conciliación
  lo cubre.

### Pruebas

- Unitarias: `WhopPaymentsTests` (firma con el vector oficial, ajustes, retorno).
- PostgreSQL: `WhopPaymentsPostgresTests` (activación, idempotencia,
  discrepancias, renovación, reembolso, cancelación) contra un Whop falso.
- Sandbox real: `e2e/whop-sandbox.mjs` en el repositorio web (rechazo y compra
  aprobada, con un único correo de bienvenida en Mailpit).

## Verificación y pendientes de lanzamiento

Para preparar Staging y el enlace móvil, consulta [la configuración del
correo de membresía](../communications/transactional-email-v1.md#bienvenida-de-membresía-simulada).
La [prueba Playwright de Auth](../../../tests/CoppAddresd.Auth.E2EHost/paid-welcome.mjs)
verifica el checkout, la entrega SMTP y el contrato del alta nativa.
La prueba PostgreSQL `PaidLinkedEmailVerificationTests` comprueba ambas variantes
de alta, separación de comprobantes, vigencia de la sesión, canje concurrente,
reenvío de ERP y recuperación condicionada a la confirmación.
Para verificar la entrega real en Mailpit, ejecutar
`tests/CoppAddresd.Auth.E2EHost/app-email-activation.mjs` con
`COP_CHECKOUT_QA_AUTH`, `COP_CHECKOUT_QA_ORIGIN` y `COP_CHECKOUT_QA_MAILPIT`
apuntando a servicios de prueba en loopback. La prueba no usa destinatarios
reales ni abre el dominio del enlace.

El repositorio web también contiene pruebas Playwright de checkout.
`e2e/paid-membership-lifecycle.mjs` verifica ciclo, recarga, replay, conflicto,
importe y clave de compra. `e2e/paid-customer-journey.mjs` usa PostgreSQL,
Mailpit, Auth, API, Gateway y los dos frontends locales para verificar alta,
vinculación, onboarding, generación y acceso tras vencer, renovar o cancelar.
El script [seed de QA](../../../scripts/qa/seed-paid-customer-journey.sql)
solo admite una base desechable `copp_review_*`.

El proveedor en vivo es Whop (ver arriba). La política comercial de
reembolsos, la declaración de impuestos y los textos legales siguen siendo
decisiones del negocio, que también tiene que configurar la cuenta de
producción.
