# AWA-110 · Entrega de recuperación por Amazon SES

Auth usa Amazon SES en Ohio (us-east-2) para la plantilla PWD-01 cuando la
variable de repositorio `AUTH_PASSWORD_RESET_TRANSPORT_DEV` vale `Ses`.
No se cambian los enlaces, la validación de tokens, las claves de protección
de datos ni los demás correos de Auth, que conservan su configuración SMTP.

El dominio `coppadresd.com` tiene verificación y DKIM en esa región. SES
debe tener acceso de producción para entregar a destinatarios no verificados.
La supresión de rebotes y quejas sigue activa.

El rol de tarea `cooppadresd-auth-password-reset-ses` tiene solo
`ses:SendEmail` sobre la identidad del dominio y la condición
`ses:FromAddress` igual a `info@coppadresd.com`. Solo las tareas de ECS
de la cuenta en Ohio pueden asumirlo. El despliegue de backend puede pasar
ese rol a ECS, no asumirlo. No se usan credenciales estáticas de SES.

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
