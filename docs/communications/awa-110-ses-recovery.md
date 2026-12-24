# AWA-110 · Entrega de recuperación por Amazon SES

Auth usa Amazon SES en Ohio (us-east-2) para la plantilla PWD-01 cuando la
variable de repositorio `AUTH_PASSWORD_RESET_TRANSPORT_DEV` vale `Ses`.
No se cambian los enlaces, la validación de tokens, las claves de protección
de datos ni los demás correos de Auth, que conservan su configuración SMTP.

El remitente es `info@antaresbiohacking.com`. El dominio
`antaresbiohacking.com` tiene verificación, DKIM y MAIL FROM propio
(`mail.antaresbiohacking.com`) en esa región. SES
debe tener acceso de producción para entregar a destinatarios no verificados.
La supresión de rebotes y quejas sigue activa.

El rol de tarea `cooppadresd-auth-password-reset-ses` tiene solo
`ses:SendEmail` sobre las identidades verificadas y la condición
`ses:FromAddress` limitada a `info@antaresbiohacking.com` y al remitente
anterior, `info@coppadresd.com`. El anterior se conserva mientras `main` lo
use y para poder volver atrás; se retira después de publicar este cambio.
`Email__From` (deploy-backend.yml) y `SesEmailSender.ApprovedSender` deben
cambiar juntos: si difieren, Auth no arranca con SES. Solo las tareas de ECS
de la cuenta en Ohio pueden asumirlo. El despliegue de backend puede pasar
ese rol a ECS, no asumirlo. No se usan credenciales estáticas de SES.

El stack de desarrollo no envía correo: el overlay retira SES y apunta SMTP a
`localhost`. El envío real se comprueba al publicar en `main`.

Después del despliegue, verifica el estado de Auth en ECS y solicita un
enlace mediante el flujo normal con la cuenta QA autorizada. CloudWatch
debe indicar `Correo PWD-01: aceptado por Amazon SES`. La aceptación por
el proveedor no prueba por sí sola que el mensaje llegó al buzón.

Para volver a SMTP, establece la variable a `Smtp` y vuelve a desplegar
Auth. El renderizador retira el rol dedicado y la región de SES sin tocar
los demás ajustes del servicio. Durante esta incidencia, SMTP de Microsoft
365 no es una alternativa funcional hasta corregir su autenticación.

## Activación de membresía por SES

La variable de repositorio `AUTH_ACTIVATION_TRANSPORT_DEV` (`Smtp` por defecto)
envía por SES solo los correos del worker de activación pagada
(`PAID-ACTIVATION-APP-DEMO` y `PAID-ACTIVATION-DEMO`) con `Ses`. Usa el mismo
remitente, región y rol de tarea que la recuperación. El correo de verificación
del checkout, las invitaciones y bienvenidas del ERP y los códigos OTP siguen
por SMTP.

Los dos transportes son independientes: el rol dedicado se aplica si alguno
vale `Ses` y se retira solo cuando ambos vuelven a `Smtp`. Tras el despliegue,
CloudWatch debe indicar `Correo PAID-ACTIVATION-APP-DEMO: aceptado por Amazon SES`.

## Todos los correos de Auth por SES

La variable `AUTH_EMAIL_TRANSPORT_DEV` (`Smtp` por defecto) con `Ses` envía
por SES todo el correo de Auth: recuperación, activación, verificación del
checkout, invitaciones y bienvenidas del ERP, códigos OTP y aviso de
eliminación de cuenta. Sustituye al remitente SMTP; no cambia plantillas,
enlaces ni el remitente `info@antaresbiohacking.com`. Los mensajes siguen limitados
a un solo destinatario y SES no registra direcciones ni enlaces.

Los tres transportes (`AUTH_PASSWORD_RESET_TRANSPORT_DEV`,
`AUTH_ACTIVATION_TRANSPORT_DEV` y `AUTH_EMAIL_TRANSPORT_DEV`) son
independientes; con el general en `Ses` los otros dos quedan redundantes.
El rol dedicado se retira solo cuando los tres vuelven a `Smtp`. Después de
confirmar el envío real de cada tipo, se pueden retirar los dos específicos y
la configuración SMTP.

El display name del remitente no se envía por SES (solo la dirección), igual
que en recuperación y activación.
