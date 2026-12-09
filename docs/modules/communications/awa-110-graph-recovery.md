# AWA-110 · Recuperación por correo con Microsoft Graph

El cambio es optativo y solo afecta el correo de recuperación (`PWD-01`). Las invitaciones, el correo de bienvenida y el entorno local conservan el proveedor previo. Si el flag no está activo, producción conserva SMTP.

1. En Entra, registrar una aplicación de un solo tenant para recuperación. En Exchange Online, asociar su principal de servicio y asignar **Application Mail.Send** con un scope que contiene únicamente el buzón remitente vigente de Auth (`Email:From`). No conceder el rol sin scope ni el permiso global `Mail.Send` en Entra. Verificar con `Test-ServicePrincipalAuthorization` que el remitente esté dentro del scope y otro buzón controlado esté fuera. El `SenderObjectId` es el ID del usuario/buzón que envía, no el ID del principal de la aplicación.
2. Guardar el secreto de cliente como texto en `cooppadresd/auth-reset-graph` en Secrets Manager (`us-east-2`). Conceder a la función de **ejecución** de las tareas Auth lectura de ese ARN exacto y, si se usa una clave propia, descifrado de esa clave. No copiar el valor a GitHub, a comandos, a logs ni a la bitácora.
3. Configurar las variables del repositorio backend `AUTH_RESET_GRAPH_TENANT_ID`, `AUTH_RESET_GRAPH_CLIENT_ID`, `AUTH_RESET_GRAPH_SENDER_ID` (GUID) y `AUTH_RESET_GRAPH_SECRET_ARN` (ARN del secreto, no el valor). Al activar `AUTH_RESET_GRAPH_ENABLED=true` y desplegar Auth se inyecta la referencia de Secrets Manager. El pipeline vuelve a quitar estos campos si se desactiva el flag.
4. Solicitar una recuperación para el buzón QA autorizado. El endpoint de recuperación responde 202 de forma genérica. En CloudWatch confirmar además `Correo PWD-01: aceptado por Microsoft Graph`, y verificar entrega en el buzón antes de probar el enlace en el teléfono. El 202 de Graph tampoco demuestra entrega final. No pegar ni guardar el enlace ni el token.

Si hay un problema de rollout, desactivar `AUTH_RESET_GRAPH_ENABLED` y desplegar Auth sin el override. Esto devuelve el comportamiento anterior de SMTP, no certifica que SMTP funcione. No alterar los flags del corte ni el anillo de claves.

Referencias: [Exchange Online RBAC para aplicaciones](https://learn.microsoft.com/en-us/exchange/permissions-exo/application-rbac) · [Graph `sendMail`](https://learn.microsoft.com/en-us/graph/api/user-sendmail?view=graph-rest-1.0).
