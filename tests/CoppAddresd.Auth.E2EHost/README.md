# Activación por SMS sin correo

Este host verifica la app con Auth, Identity y PostgreSQL reales. Sustituye solo
el cliente de red de Twilio. No envía SMS, correo ni llamadas reales.

Requiere una base local cuyo nombre empiece por `copp_review_`, con los esquemas
de Auth y API migrados. Los cuatro pacientes de prueba usan los documentos
`QA-OTP-NO-EMAIL`, `QA-OTP-EXPIRED`, `QA-OTP-WRONG`, `QA-OTP-BAD-EMAIL`, el país
`1` y los números ficticios `2025550101` a `2025550104`. Todos carecen de correo
salvo el último, que usa `not-an-email` para comprobar que la validación sigue
activa. La aplicación `app` debe existir y estar activa en Auth.

La configuración se suministra por variables de entorno o archivo privado,
nunca en Git: `ConnectionStrings__DefaultConnection`, `Jwt__Secret`,
`Jwt__Issuer`, `SkipDatabaseInitialization=true`, `COP_E2E_OUTPUT` (bajo `/tmp`)
y las opciones `Twilio__*` con valores exclusivamente sintéticos de prueba.

```sh
dotnet run --project tests/CoppAddresd.Auth.E2EHost
```

El host solo escucha en `127.0.0.1:5125`. Con la app en Vite (`5173`), desde la
raíz del backend:

```sh
COP_E2E_OUTPUT=/tmp/mi-evidencia \
COP_E2E_DATABASE=copp_review_mi_base \
COP_E2E_AUTH_URL=http://127.0.0.1:5125 \
node tests/CoppAddresd.Auth.E2EHost/activation.mjs
```

El script necesita Playwright instalado en el repositorio hermano de la app
(`COP_E2E_APP_DIR` permite otra ubicación) y un contenedor PostgreSQL local
en el contexto Docker `default`. `COP_E2E_POSTGRES_CONTAINER` permite usar otro
contenedor en lugar de `copp-qa-postgres-20261013`. Reinicia únicamente
los usuarios sintéticos vinculados a los cuatro documentos dentro de esa base.
Los códigos `123456`, `000000` y `999999` simulan aprobación, verificación
consumida/vencida y rechazo. Nunca se aceptan en la integración de producción.

## Inicio de sesión por correo (KAN-117)

La prueba `e2e/email-login.mjs` de la app usa el flujo normal del navegador.
Levanta Vite con el proxy al Gateway local. El Gateway debe enrutar a Auth
y a la API, ambos conectados a una base PostgreSQL desechable con sus
migraciones aplicadas. Configura el mismo emisor y la misma clave JWT
sintéticos para ambos servicios.

Siembra un paciente con `DevPatient` en Auth después de migrar ambos
esquemas. Usa su correo, contraseña e IDs de Auth y perfil vinculado como
entrada. Ejecuta desde el repositorio de la app:

```sh
COP_E2E_APP_URL=http://127.0.0.1:5173 \
COP_E2E_PATIENT_EMAIL="$qa_patient_email" \
COP_E2E_PATIENT_PASSWORD="$qa_patient_password" \
COP_E2E_USER_ID="$qa_auth_user_id" \
COP_E2E_PROFILE_ID="$qa_patient_profile_id" \
node e2e/email-login.mjs
```

Comprueba credenciales inválidas, aceptación del correo con mayúsculas,
identidad y perfil reales, restauración con la cookie HTTP-only y cierre de
sesión. La prueba ejecuta las solicitudes contra los servicios locales.

## Recuperación mediante enlace (KAN-117)

Usa el mismo Gateway, la misma base desechable y un paciente sintético con
correo confirmado. Agrega la web pública de Copp Adresd sobre HTTPS local,
con su proxy de Vite al Gateway, y un buzón SMTP local de Mailpit.
Configura Auth con `Email__PasswordResetUrl` apuntando a la ruta HTTPS
`/recuperar-cuenta`, y con `Email__Provider=Smtp` y host y puerto del buzón
de captura. Para la prueba con dos réplicas, configura el mismo
`DataProtection__KeyRingPath` en ambas y enruta la confirmación en el Gateway
a la segunda réplica.

Desde la app ejecuta `node e2e/email-recovery.mjs` con las variables de
paciente de la prueba de inicio de sesión y además:

- `COP_E2E_RESET_URL` con la URL HTTPS local de la página pública.
- `COP_E2E_INBOX_URL` con la URL HTTP local de la API de Mailpit.
- `COP_E2E_NEW_PASSWORD` opcional con la contraseña nueva del paciente sintético.
- `COP_E2E_BROWSER=webkit` opcional para probar con WebKit.

La prueba actualiza la contraseña del paciente. Usa su contraseña vigente
y elige una nueva distinta en cada repetición.

Para probar el vencimiento, ejecuta el host E2E en `:5125` con
`COP_E2E_EXPIRE_RESET_LINKS=true` y el mismo anillo de claves. Enruta solo la
confirmación a ese host. Ejecuta la prueba con la misma variable para
verificar que el enlace vencido se rechaza y la sesión previa sigue activa.

## Activación de membresía desde la app (KAN-116)

`paid-welcome.mjs` hace el pago simulado desde la página real de checkout,
recupera el mensaje capturado por Mailpit y prueba el alta móvil y la
vinculación con una cuenta existente contra Auth y PostgreSQL. No prueba
la asociación del sistema operativo ni visita el dominio del enlace.

Usa una base desechable con las migraciones de Auth y API y aplica
`scripts/qa/seed-paid-customer-journey.sql` para publicar el contenido
sintético. Levanta el checkout Vite con el proxy al Auth de la prueba
y el flag `VITE_PAID_ACTIVATION_DEMO=true`. Usa
[modo Development o Staging](../../docs/modules/communications/transactional-email-v1.md#bienvenida-de-membresía-simulada).
En Staging configura Mailpit con STARTTLS y confianza local en su
certificado, un directorio persistente de claves y ambos correos permitidos.

```sh
COP_E2E_APP_DIR=/ruta/a/antares-paciente \
COP_E2E_PAID_WEB_URL=http://127.0.0.1:5174 \
COP_E2E_PAID_INBOX_URL=http://127.0.0.1:8025 \
COP_E2E_PAID_WELCOME_ORIGIN=https://paid-welcome.example.test \
COP_E2E_PAID_BUYER=buyer-one@example.test \
COP_E2E_PAID_OTHER_BUYER=buyer-two@example.test \
node tests/CoppAddresd.Auth.E2EHost/paid-welcome.mjs
```

Los correos deben ser nuevos en la base antes de cada corrida y terminar
en `@example.test`. En Development, usa el origen HTTP del checkout en
`COP_E2E_PAID_WELCOME_ORIGIN`. En Staging también se verifica el rechazo
de destinatarios no autorizados y la rotación del enlace al reenviar con
la clave del comprobante.

## Reenvío de bienvenida desde ERP (KAN-189)

`node tests/CoppAddresd.Auth.E2EHost/erp-membership-resend.mjs` crea una
compra de demostración en el navegador y abre el detalle existente del
ERP. Usa un Auth y PostgreSQL locales con `PublicCheckoutEnabled=true`,
Mailpit y los frontends de prueba. Define `COP_PUBLIC_DEMO_WEB_URL`,
`COP_PUBLIC_DEMO_INBOX_URL` y `COP_PUBLIC_DEMO_ERP_URL` en loopback y
`COP_PUBLIC_DEMO_ADMIN` y `COP_PUBLIC_DEMO_ADMIN_PASSWORD` para el
administrador sintético del ERP. Se reutiliza `COP_E2E_APP_DIR` para
localizar Playwright.

Comprueba que dos solicitudes simultáneas solo encolan un envío al
correo guardado, que el nuevo enlace sustituye al anterior y que se ve
la nueva petición en el historial. No necesita un botón nuevo del ERP.
