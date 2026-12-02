# Términos y Privacidad de la cuenta

El catálogo de Documentos legales del ERP determina la versión vigente de cada documento. Auth y API deben recibir el mismo mapa de códigos por idioma. El mapa identifica dos documentos distintos y ambos deben tener una versión publicada con contenido.

| Ajuste | Uso |
| --- | --- |
| AccountLegalConsents:EnforcementEnabled | Habilita la comprobación general de cuenta. Está apagada por defecto. El estado deshabilitado devuelve la lista vacía para cuentas sin membresía vinculada. |
| AccountLegalConsents:Documents:es:Terms | Código de Términos en español. |
| AccountLegalConsents:Documents:es:Privacy | Código de Privacidad en español. |
| AccountLegalConsents:Documents:en:Terms | Código de Términos en inglés. |
| AccountLegalConsents:Documents:en:Privacy | Código de Privacidad en inglés. |

La activación simulada usa los códigos de las semillas de prueba cuando el mapa está vacío y la comprobación está apagada. Al configurar el mapa o habilitar la comprobación, Auth requiere los dos códigos explícitos del idioma. Para la habilitación con clientes reales, usar los códigos aprobados de ambos documentos en el ERP.

Las rutas originales de activación crean la cuenta, los dos recibos y el vínculo en la misma transacción. La web recibe un conflicto si se publica una versión nueva durante el trámite. Volver a cargar el documento permite completar la misma alta con los identificadores vigentes.

## Alta de cuenta antes del consentimiento (app)

La app puede verificar la invitación con `POST /api/auth/paid-activation/demo/app/prepare-account` y crear la cuenta con `POST /api/auth/paid-activation/demo/app/complete-account`. La invitación, elegibilidad, verificación de correo y vinculación transaccional no cambian. Esta variante recibe nombre, apellido y contraseña. No solicita contacto de emergencia ni crea recibos de consentimiento. Las rutas anteriores mantienen su contrato para builds existentes.

Una cuenta vinculada puede iniciar sesión aunque falten los documentos. El endpoint de consentimiento de cuenta devuelve los documentos publicados del idioma de la membresía, o `503 ACCOUNT_LEGAL_DOCUMENT_UNAVAILABLE` mientras no estén disponibles. La API de Wellness Journey conserva la compuerta de los recibos vigentes para cuestionario y generación. Después de publicar y aceptar los documentos, la persona continúa con la misma cuenta y membresía, sin canjear otro enlace.

## Recibo y vigencia

- Un recibo de cuenta usa los ámbitos *account-terms* o *account-privacy*. Conserva el identificador de cuenta, el de la versión publicada, el idioma y la fecha UTC del servidor. El campo JSON *disclosure_snapshot* contiene la IP y el agente de usuario de la solicitud. El agente de usuario se limita a 512 caracteres. Los recibos anteriores conservan sus referencias y metadatos.
- Una aceptación vigente pertenece a la cuenta, el ámbito, el idioma y la versión publicada correspondiente. La publicación de una versión actualiza el puntero del documento. Los recibos de la versión previa siguen consultables.
- Los recibos del alta demo anterior cuentan para el mismo documento demo si coinciden la versión y el idioma. La fila conserva su ámbito original al volver a consultar o aceptar.
- La escritura serializa por cuenta y bloquea en lectura los documentos que se están aceptando hasta terminar la transacción. Una versión ajena u obsoleta devuelve conflicto. Un reintento de la misma escritura, o la aceptación concurrente de la misma versión, devuelve el recibo existente.
- La publicación incompleta devuelve indisponibilidad de documentos. La aplicación puede volver a pedir el estado tras la publicación. Los permisos de funciones concretas usan sus ámbitos contextuales y su política existente.

## Estado y aceptación autenticados

- GET */api/v1/me/account-legal-consents?locale=es* devuelve la variante resuelta, la habilitación y los documentos vigentes con su recibo y fecha cuando correspondan. Solo la audiencia móvil autenticada puede usarlo. La identidad se toma de la sesión.
- POST */api/v1/me/account-legal-consents/acceptances* recibe *versionId*, *locale* e *idempotencyKey*. Devuelve el recibo. Una versión reemplazada o una variante distinta devuelve 409 con un código recuperable. Una publicación incompleta devuelve 503.
- El recorrido de membresía de demostración usa el idioma registrado al activar, tanto en estos endpoints como en el control de acceso a objetivo y generación. El idioma resuelto se devuelve al cliente para que envíe la misma variante. El acceso a objetivo y generación exige una membresía activa y los recibos vigentes de la cuenta.
- Antes de habilitar la comprobación general, verificar la disponibilidad de ambos documentos. El acceso de membresía conserva su comprobación propia aunque la comprobación general esté deshabilitada.

## Pruebas

Las pruebas unitarias cubren español, inglés, versiones pendientes, publicación y reintento. La prueba PostgreSQL usa una base desechable y verifica la serialización, los metadatos y el evento de auditoría. Configurar una conexión de pruebas en loopback con el procedimiento descrito en [Consentimientos legales](README.md).
