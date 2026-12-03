# AWA-158 · Privacidad de IA en el backend

AiServiceClient redacta identificadores reconocibles en ambos modos de chat,
inyección proactiva y comentarios de feedback. WhatsApp comparte la ruta de
chat y usa el número de teléfono para la entrega transaccional a Meta. Los
IDs del sobre autenticado siguen sirviendo para autorización, continuidad de
hilo y deduplicación antes de cruzar la frontera al proveedor.
Las rutas de IA generan una correlación de servidor. Los logs del historial
y la revocación de voz omiten los IDs de la ruta.

| Ruta | Frontera |
| --- | --- |
| Chat, SSE y WhatsApp | AiServiceClient.BuildChatPayload construye el sobre. El reintento por sincronización reutiliza el adaptador. Si falla la generación para WhatsApp, el canal responde con texto fijo local. |
| Planes, narrativa, traducción, evaluaciones y documentos | Los clientes HTTP envían solicitudes internas. AI Service construye y redacta los prompts y las entradas de embeddings. Los clientes de metadatos de podcast, sugerencias semanales y resumen de ciclo apuntan a rutas no registradas en el checkout de AI inspeccionado. |
| Motor 365 | El adaptador optativo admite 127.0.0.1 y envía un contrato de nutrición y ejercicio sin ID de paciente. |
| Laboratorio | El multipart interno lleva un nombre neutro y omite IDs. El ID necesario para consentimiento queda en opciones locales del HttpClient. El AI Service procesa texto de PDF y usa visión para imágenes según su configuración. |
| Food AI | FoodAiClient.SendImageAsync usa un nombre neutro y un UUID de un solo envío. ProviderPrivacy:BlockRemoteVision permite detener el análisis antes de HTTP y almacenamiento. Su valor predeterminado es false. |
| Voz | AiServiceClient y VitaVoiceProxyController usan el AI Service interno. El bloqueo de nuevas sesiones y callbacks es optativo en la configuración de AI Service. |

Las pruebas de frontera están en AiServiceClientTests y
FoodAiClientSendImageTests. Usan un transportador HTTP falso. Para laboratorio,
el AI Service actualizado debe estar disponible antes del backend actualizado,
ya que acepta el formulario sin los IDs requeridos por las versiones previas.
