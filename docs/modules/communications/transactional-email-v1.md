# Correo transaccional v1

KAN-98 implementa el catálogo de la sección 3 de *Plantillas de comunicación
Copadres v1.0*. Auth Service renderiza el mensaje a través de
`TransactionalEmailTemplate.Build`. El consumidor entrega el resultado a
`IEmailSender.SendAsync`. La ejecución por eventos, el recordatorio de las 48
horas y la pantalla de restablecimiento corresponden a la orquestación.

| Código | Mensaje | Variables |
| --- | --- | --- |
| BIEN-01 | Bienvenida tras el pago | `nombre`, `correo_pago`, `enlace_descarga`, `soporte_whatsapp` |
| ACT-01 | Cuenta activada | `nombre`, `correo_pago`, `enlace_plataforma`, `soporte_whatsapp` |
| ACT-02 | Activación pendiente | `nombre`, `correo_pago`, `enlace_descarga` |
| PWD-01 | Restablecimiento de contraseña | `correo_pago`, `enlace_restablecer`, `vigencia_enlace` |
| NUT-01 | Primer plan nutricional publicado | `nombre`, `resumen_dia`, `fecha`, `duracion`, `enlace_nutricion` |
| NUT-02 | Nueva versión del plan | `nombre`, `enlace_nutricion` |
| INV-01 | Inventario bajo | `medicamento`, `cantidad`, `dias_restantes`, `enlace_inventario` |

El catálogo contiene asunto, preheader, título, acción, recuadro y texto de
cada versión ES/EN. El idioma usa español como respaldo. El formato alternativo
de texto sale del mismo contenido que el HTML. El resumen usa como máximo 200
caracteres visibles. Envía solo el menú para ese campo. Inventario admite el
nombre del producto y cantidades explícitas. El renderer utiliza las variables
del contrato y escapa su valor en HTML.

El consumidor proporciona todas las URLs de acción. Deben ser HTTPS y
corresponder al entorno oficial. Si falta una URL, la composición falla.
`PAID-ACTIVATION-DEMO` solo acepta URLs HTTP o HTTPS de loopback.
`PAID-ACTIVATION-APP-DEMO` solo acepta el origen HTTPS de Staging configurado
en Auth y las rutas de bienvenida.
Para correos de cuenta, el destinatario es el correo de acceso. Si se omite
`correo_pago`, se usa el destinatario. El nombre, fecha, duración y resumen
tienen textos alternativos si faltan. `vigencia_enlace` toma los 60 minutos
del proveedor de Identity. El número de soporte puede venir de la configuración.

## Configuración

El nombre público por defecto es **Vita by Antares**. Al construir el remitente SMTP y el valor de `{{marca}}`, los valores históricos exactos (incluidos «Agentic Wellness IA» y «Agentic Wellness AI», la marca anterior) se muestran como la marca vigente. Los nombres personalizados siguen siendo válidos. La dirección oficial de contacto y las direcciones de transporte conservan sus valores configurados.

- `Email:Transactional:Name`, `LogoUrl`, `AccentColor` y `SupportWhatsApp` definen la marca. El logo usa `Email:WelcomeLogoUrl` como respaldo.
- `Email:Transactional:Templates:{código}:{Es|En}` admite `Subject`, `Preheader`, `Title`, `Button` y `Callout`. Cada texto admite las variables de su propia plantilla.
- SMTP registra código y estado. Omite asunto, cuerpo y enlaces. El restablecimiento y las dos plantillas de activación de prueba también omiten el destinatario.

Ejemplo con valores ficticios para previsualizar el contrato:

```json
{
  "code": "NUT-01",
  "recipient": "ana@example.invalid",
  "language": "es-CO",
  "variables": {
    "nombre": "Ana",
    "resumen_dia": "Avena y fruta en el desayuno",
    "fecha": "20 de noviembre de 2026",
    "duracion": "4 semanas",
    "enlace_nutricion": "https://preview.example.invalid/nutrition"
  }
}
```

## Enlaces de restablecimiento

La app solicita el enlace en `POST /api/auth/account/password-reset/request`.
Cuando acepta la solicitud en la cola, Auth responde con el mismo `202` sin
cuerpo para todo correo válido, exista o no la cuenta. La consulta de la
cuenta, la decisión de envío y el envío quedan en el trabajador en segundo
plano. Solo envía `PWD-01` si el correo identifica una sola cuenta activa
con acceso vigente a la app, sin suspensión ni perfil de paciente inactivo,
y el correo está confirmado **o** la cuenta no tiene contraseña (`PasswordHash`
es `null`). Una cuenta con contraseña y correo sin confirmar no recibe enlace.
La cola en memoria mantiene un minuto entre solicitudes procesadas por correo
y réplica. La plantilla usa un texto común en español e inglés que sirve
para crear la primera contraseña o reemplazar la existente.

Configurar `Email:PasswordResetUrl` con la URL HTTPS pública y la ruta
`/recuperar-cuenta`. El identificador, token y lenguaje viajan en el fragmento
de URL, que la página borra al abrirse. La página entrega el token a
`POST /api/auth/account/password-reset/confirm` dentro del cuerpo de la
solicitud. En la misma transacción, Auth guarda la contraseña, confirma el
correo si aún no estaba confirmado e invalida la renovación de las sesiones
existentes. Los tokens de acceso ya emitidos conservan su vencimiento. El
enlace vence en 60 minutos y está ligado al sello de seguridad de Identity.
Configurar o cambiar la contraseña mediante Identity rota ese sello e invalida
los enlaces anteriores, incluso los que todavía no se habían usado.

Fuera de Development, Auth requiere SMTP y un anillo de claves persistente.
En ECS Fargate, `deploy-backend.yml` configura `DataProtection__Store=Database`
y `Email__PasswordResetUrl=https://www.agenticwellness.ai/recuperar-cuenta`.
Todas las réplicas usan `ConnectionStrings__DefaultConnection` y comparten
`auth."DataProtectionKeys"` con el nombre de aplicación `CoppAddresd.Auth`.
No necesitan volumen. Sin `DataProtection__Store`, se conserva la opción
`DataProtection__KeyRingPath` con un directorio absoluto existente y compartido.

Al desplegar en `dev`, la tarea de Auth aplica `AddDataProtectionKeys` al
arrancar, usando `auth.__ef_migrations_history`. Luego carga el anillo y
crea la primera clave si falta, antes de aceptar tráfico. PostgreSQL serializa
esa inicialización entre réplicas. El paso ECS `--migrate` de la API no
interviene y el despliegue normal no requiere una migración manual. No usar
`SkipDatabaseInitialization=true` en el primer despliegue salvo que ya se
haya aplicado la migración de Auth.

Verificar que la web HTTPS, las dos rutas de Auth y la entrega SMTP funcionan
antes del corte. El transporte de Auth usa `Email__SmtpUsername`,
`Email__SmtpPassword` y `Email__From`. Restringir el acceso a la tabla y a
los respaldos de PostgreSQL, con cifrado de infraestructura en reposo.
El almacén EF no cifra por sí mismo el XML de las claves. Conservar el anillo
al volver a desplegar o restaurar la base. Cambiar de almacén sin trasladar
las claves invalida los tokens todavía vigentes del almacén anterior.

### Corte del acceso por identificación (AWA-110)

`Auth__LegacyPatientIdentityEnabled` conserva su valor por defecto `true`
durante la transición. Antes de ponerlo en `false` en el entorno que atiende
a la app, verifica lo siguiente en ese mismo entorno:

- Un paciente heredado del flujo de cédula y SMS, sin contraseña y con el
  correo sin confirmar, pide el enlace, crea su primera contraseña y vuelve
  a entrar por correo en la misma cuenta. El canje confirma el buzón, no la
  identidad del paciente. Producto aceptó el riesgo residual de que alguien
  distinto pueda controlar el correo registrado y tomar acceso a esa cuenta.
- La página HTTPS recibe el enlace emitido por Auth. Una réplica genera el
  enlace y otra lo canjea. Un segundo canje falla y la sesión anterior no
  puede renovarse. El usuario vuelve a entrar por correo con el mismo perfil.
- Una activación nueva y una de correo existente conservan un solo usuario.
  El enlace abre la app instalada, puede canjearse y lleva desde la asociación
  de cuenta y los consentimientos hasta el cuestionario. Verifica que las
  cuentas heredadas afectadas tienen correo recuperable, con la reconciliación
  de [AWA-115](../motor-365/awa-115-migration.md) antes de retirar la ruta
  alternativa.
- Verifica la recuperación desde cada variante de alta. El código de compra
  o un enlace emitido en el checkout no confirma que la persona controle ese
  buzón. Esas cuentas ya tienen contraseña y empiezan con `EmailConfirmed=false`. El
  restablecimiento no les envía correo. Después de crear la cuenta, Auth
  vuelve a encolar el enlace de bienvenida por SMTP. Al abrir ese enlace y
  continuar con la cuenta vinculada, la app confirma el correo sin repetir
  el alta. Comprueba envío, canje de un solo uso y recuperación para ambas
  variantes antes de anunciar el corte.
- El cliente de vinculación de WhatsApp deja de usar `id-lookup`, `send-otp`
  y `verify-otp`, o ya no está habilitado en ese entorno. Para eso, pon
  `WhatsApp__Binding__LegacyDocumentEnabled=false` junto con el corte. El bot
  vincula entonces solo con el código de un solo uso que la app emite en
  `POST /api/v1/people/me/whatsapp-link/code` (ver
  [WhatsApp](../whatsapp/README.md#vinculación-con-código-de-la-app-awa-110)).
  Verifica que la versión de la app publicada muestra ese código. Verifica también que
  la eliminación de cuenta desde la web se completa sin consultar el documento
  ni enviar OTP por esas rutas. Las versiones de la app que dependan de estos
  pasos deben quedar fuera de uso.

En `false`, Auth deja de publicar `id-lookup`, `send-otp`, `verify-otp`,
`recovery-code`, `recover-password` y `set-first-password` y rechaza el login
por documento en la ruta compartida. `OtpService` también deja de resolver
pacientes por documento (consulta, envío y verificación), de modo que las dos
alternativas de eliminación de cuenta por documento (contraseña y OTP) quedan
cerradas por igual. La eliminación desde la app, que parte de la sesión por
correo, sigue disponible. El login por correo, ERP, la activación
pagada y el OTP independiente para eliminar una cuenta quedan intactos.
Auth rechaza una configuración de corte si la recuperación por enlace no está
habilitada. Para volver atrás, restaura el flag a `true` y reinicia Auth en
todas las réplicas. No reviertas la unicidad de correo ni recrees perfiles.

En `POST /api/auth/login`, el bloqueo por intentos fallidos mantiene `401`
y el campo `message`, y añade `code: "account_locked"`. Una contraseña
incorrecta sin bloqueo o una cuenta inexistente no devuelven ese código.

## Bienvenida de membresía simulada

La prueba de KAN-116, KAN-58 y KAN-86 usa el checkout de demostración
con un buzón de captura local. Activa `VITE_PAID_ACTIVATION_DEMO=true` en
Vite sin URL de checkout real. Configura Auth en `Development` con
`PaidActivationDemo__Enabled=true`, `PaidActivationDemo__WebBaseUrl` con
el origen de la web local y `Email__Provider=Smtp` con un host SMTP de
loopback. Fuera de esa configuración, una solicitud válida de simulación
recibe 404 en Development.

Auth registra la confirmación y encarga la bienvenida en una sola escritura
por `paymentId`. La cola usa PostgreSQL y reintenta el envío ante fallos SMTP.
El reenvío usa el recibo opaco del navegador con una pausa de cinco segundos
entre solicitudes válidas y rota el enlace anterior. Los enlaces se emiten en
ES/EN, vencen a los 30 minutos por defecto y se usan una sola vez. Un fallo de
SMTP conserva el pago y permite otro intento. El anillo de claves compartido
es necesario para conservar enlaces si Auth se inicia con un nuevo directorio
de claves o se ejecuta con varias instancias.

La página verifica el enlace y lo intercambia por una cookie HttpOnly de
configuración antes de retirarlo de la URL. La cookie permite retomar la misma
activación tras recarga o respuesta perdida. La redención vincula el pago
simulado a una cuenta existente después de autenticarla con audiencia `app`.
Para un correo nuevo, el alta de prueba guarda el usuario, su acceso a la app,
perfil, contacto de emergencia y ambos recibos vigentes en la transacción
que vincula el pago. El usuario entra a la app con la sesión Auth habitual.
Esta ruta web heredada solo está disponible en Development.
`PaidActivationDemo__AppBaseUrl` debe usar el mismo host local que la web.

El script `scripts/qa/seed-paid-customer-journey.sql` publica los dos
documentos sintéticos por idioma sobre la infraestructura legal existente.
Los contenidos y campos de contacto aprobados para producción se acuerdan
con KAN-119 y el equipo de producto. El piloto local usa `PAID-ACTIVATION-DEMO`,
la misma maqueta visual del catálogo con contenido ES/EN marcado como simulado,
y el transporte SMTP existente. La bienvenida de altas
ERP conserva su disparador y contenido por permisos.

### Piloto aislado de Staging

La confirmación sigue siendo simulada y nunca cobra. Staging entrega por SMTP
el mensaje `PAID-ACTIVATION-APP-DEMO` únicamente a los destinatarios de prueba
configurados. No habilites el piloto sobre datos de producción. Production
mantiene deshabilitados el checkout y la activación de demostración.

- Configura Auth y API con `ASPNETCORE_ENVIRONMENT=Staging` y una base de datos
  aislada. Habilita `PaidActivationDemo__Enabled=true` en Auth y
  `WellnessJourneyDemo__Enabled=true` en API cuando el piloto use el
  cuestionario y la generación demo existentes.
- En Auth, configura `PaidActivationDemo__WebBaseUrl` con el origen HTTPS
  público de los enlaces, sin rutas ni puertos no estándar. Usa
  `PaidActivationDemo__AllowedEmails__0`, `__1`, etc. para los correos exactos
  de los participantes. Una dirección no autorizada no crea un pago ni
  encola correo.
- Usa `Email__Provider=Smtp`, `Email__SmtpHost`, `Email__SmtpPort`,
  `Email__SmtpUseSsl=true` y un remitente verificado en `Email__From`.
  Define las credenciales del relay en el gestor de secretos del entorno.
  Monta `DataProtection__KeyRingPath` como directorio absoluto con permisos
  restringidos, cifrado en reposo y compartido entre réplicas.
- Publica los dos documentos de cuenta por idioma en la misma base y
  configura el mismo mapa `AccountLegalConsents__Documents` en Auth y API si
  no usas los códigos sintéticos de QA. Permite los orígenes efectivos de
  la web y las WebViews de la app en la configuración CORS del entorno.

En Staging, tanto la confirmación como el reenvío requieren la
`checkoutKey` del comprobante. Auth guarda el hash. El reenvío devuelve el
mismo 202 para claves incorrectas o pagos desconocidos. Cuando se reenvía,
el correo anterior pierde vigencia. La cola tampoco entrega envíos
pendientes a una dirección que ya no está autorizada.

El correo usa `/activar-membresia` o `/activate-membership`. El identificador
y la prueba viajan solo en el fragmento. La app llama a
`/api/auth/paid-activation/demo/app/prepare` con el identificador y la prueba,
sin cookie. La respuesta trae el correo verificado, el paso pendiente y un
ticket de configuración distinto de la cookie web. Abrir o preparar
el enlace no lo canjea. El ticket no sobrevive a la expiración o rotación del
enlace original.

Para cuentas nuevas, `/app/complete` guarda el perfil, dos aceptaciones
versionadas y la vinculación junto con el canje del enlace. Para una cuenta
existente, `/app/redeem` exige un token JWT vigente de esa cuenta con audiencia
`app`. Ambas rutas aceptan el reintento de la misma operación con el ticket
vigente, sin duplicar cuentas ni consentimientos. `GET /app/status` comprueba
si la cuenta autenticada tiene un pago vinculado. La API de bienestar valida
aparte la membresía activa, el perfil apto y los consentimientos vigentes.

### Comprobación privada en Vita by Antares de producción

El mismo sitio y el mismo servicio Auth admiten una comprobación de **correo
de bienvenida con pago simulado**. No hace cargos, no habilita la compra
pública ni convierte la fila de trazabilidad en un pago real. El checkout
normal sigue sin enviar datos al servidor. No se cambia el entorno de ECS a
`Staging` ni se aprovisiona otro backend.

- Configura `PaidActivationDemo__Enabled=true`,
  `PaidActivationDemo__ProductionTestEnabled=true`, el origen público real en
  `PaidActivationDemo__WebBaseUrl` y una fecha UTC de cierre en
  `PaidActivationDemo__ProductionTestUntil`. El SMTP existente debe usar TLS.
- Genera un código aleatorio de 32 bytes (base64url sin relleno). En un
  secreto cifrado de ECS inyecta solo el SHA-256 hexadecimal del **texto**
  del código en `PaidActivationDemo__ProductionAccessCodeSha256` y la dirección
  exacta del destinatario aprobado en `PaidActivationDemo__AllowedEmails__0`.
  Comparte el enlace privado `/membresia#checkout-test=<código>` únicamente
  con quien ejecutará la comprobación. El código jamás se incluye en el
  correo, no se versiona y no se utiliza para reclamar un pago real.
- Para permitir cualquier destinatario con una dirección válida en esa
  comprobación, configura `PaidActivationDemo__ProductionAllowAllRecipients=true`.
  El valor predeterminado es `false`. El acceso sigue requiriendo el código
  privado, un comprobante y una ventana vigente. La opción no afecta a
  Staging ni habilita envíos desde el checkout público.
- Genera una clave dedicada con
  `dotnet run --project tools/PaidWelcomeKeyRing -- /ruta/privada/key.xml`.
  Inyecta su XML como `PaidActivationDemo__ProductionKeyXml` desde el mismo
  secreto de ECS. Todas las réplicas usan la misma clave de solo lectura. No
  cambies la clave durante la vigencia de los enlaces ni la reutilices para
  otros flujos de Auth. La comprobación se deshabilita al vencer su ventana,
  sin modificar los demás correos de producción.
- El relay aceptado es un estado de trazabilidad, no una confirmación de
  buzón. Corrobora la llegada con el destinatario. Para deshabilitar la
  comprobación de inmediato, devuelve Auth a su revisión anterior o quita
  sus variables de la definición de tarea.

La apertura real en un teléfono también requiere un build firmado de Vita by
Antares y asociaciones nativas del mismo dominio. No apuntes al destino
legacy de Copp Adresd. Para habilitar el alta, publica el mapa de Términos y
Privacidad aprobados en ambos servicios y verifica el cuestionario contra
la integración real de producción. Esta comprobación de correo no habilita
el generador de demostración en producción.

## Previsualización y pruebas

```sh
dotnet run --project tools/WelcomeEmailPreview -- /tmp/copp-transactional-preview --transactional
COP_PLAYWRIGHT_PROJECT=/ruta/a/antares-paciente node tools/WelcomeEmailPreview/transactional-email.mjs
dotnet test tests/CoppAddresd.UnitTests --filter FullyQualifiedName~TransactionalEmailTests
```

La herramienta genera 16 archivos HTML y sus mensajes MIME con datos
ficticios. La prueba de render comprueba los enlaces, el texto alternativo y
tres tamaños de pantalla. La prueba SMTP entrega ocho mensajes a un buzón
local de captura. La revisión de Gmail, Outlook y un dispositivo móvil
requiere buzones QA autorizados y envío por el transporte configurado.
