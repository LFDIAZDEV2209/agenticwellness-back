# AWA-158 · Privacidad de IA en el backend

AiServiceClient redacta identificadores reconocibles en ambos modos de chat
y en los comentarios de feedback. En la inyección proactiva el texto lo
redacta el sistema, así que solo se reemplazan los IDs conocidos de la cuenta:
un teléfono o una fecha de cita en ese mensaje es contenido para el paciente. WhatsApp comparte la ruta de
chat y usa el número de teléfono para la entrega transaccional a Meta. Los
IDs del sobre autenticado siguen sirviendo para autorización, continuidad de
hilo y deduplicación antes de cruzar la frontera al proveedor.
Las rutas de IA generan una correlación de servidor, incluidas ambas rutas de
laboratorio y el callback de voz del backend. Los logs del historial y la
revocación de voz omiten los IDs de la ruta. El archivo de laboratorio registra
el tipo de fallo sin incluir claves de almacenamiento, IDs ni la excepción original.

| Ruta | Frontera |
| --- | --- |
| Chat, SSE y WhatsApp | AiServiceClient.BuildChatPayload construye el sobre. El reintento por sincronización reutiliza el adaptador. Si falla la generación para WhatsApp, el canal responde con texto fijo local. |
| Planes, narrativa, traducción, evaluaciones y documentos | Los clientes HTTP envían solicitudes internas. AI Service construye y redacta los prompts y las entradas de embeddings. Los clientes de metadatos de podcast, sugerencias semanales y resumen de ciclo apuntan a rutas no registradas en el checkout de AI inspeccionado. |
| Motor 365 | El adaptador optativo admite 127.0.0.1 y envía un contrato de nutrición y ejercicio sin ID de paciente. |
| Laboratorio | El multipart interno lleva un nombre neutro y UUID aleatorios en `patient_id` y `batch_id`, que el AI Service anterior exige pero no usa. El ID necesario para consentimiento queda en opciones locales del HttpClient. El AI Service procesa texto de PDF y usa visión para imágenes según su configuración. |
| Food AI | FoodAiClient.SendImageAsync usa un nombre neutro y un UUID de un solo envío. ProviderPrivacy:BlockRemoteVision permite detener el análisis antes de HTTP y almacenamiento. Su valor predeterminado es false. |
| Voz | AiServiceClient y VitaVoiceProxyController usan el AI Service interno. El bloqueo de nuevas sesiones y callbacks es optativo en la configuración de AI Service. |

## Alcance de la redacción

`AiPromptPrivacy` solo redacta valores con etiqueta explícita (nombre, documento,
dirección, teléfono) o con forma reconocible: correos, teléfonos con prefijo
internacional, celulares 3xx, fijos 60x y el formato 3-3-4. Un documento debe
contener al menos un dígito. Del nombre presentado se toma la primera palabra y
hasta tres más en mayúscula, para conservar el resto de la frase. Series de
mediciones, fechas, montos, dosis y nombres de medicamentos llegan intactos al
modelo. El teléfono no cruza dos espacios de separación y una dirección etiquetada
no consume la siguiente frase ni columna. Un nombre suelto sin etiqueta o un número en formato atípico puede pasar;
la segunda barrera es la redacción del AI Service en la frontera del proveedor.

Las pruebas de frontera están en AiPromptPrivacyTests, AiServiceClientTests y
FoodAiClientSendImageTests. Usan un transportador HTTP falso. El orden de
despliegue entre backend y AI Service no importa: ambos aceptan el formulario
de laboratorio con o sin IDs.
