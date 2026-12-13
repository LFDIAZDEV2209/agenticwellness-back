# N-R1 · Alimentos por registro para ios-protocol

## Escribir una comida

Enviar `intake.items` dentro del objeto de ingesta existente. POST y PUT comparten `NutritionIntakePayload`. Los alimentos se guardan en el orden recibido. Ejemplo de alta mediante `POST /api/v1/program/nutrition/log` con la sesión de paciente.

```json
{
  "mealCode": "des",
  "intake": {
    "source": "manual",
    "calories": 78, "proteinG": 3, "carbsG": 12, "fatG": 2, "fiberG": 2,
    "items": [
      {"name":"Pan integral","portion":"1 rebanada (30 g)","calories":78,"proteinG":3,"carbsG":12,"fatG":2}
    ]
  }
}
```

- `items` es opcional. Hasta 50 alimentos por comida. Cada `name` y `portion` es texto obligatorio de 1 a 120 caracteres, sin controles ni valores en blanco. Escribir la cantidad y unidad juntas en `portion`, por ejemplo `175 g` o `½ taza`.
- Los cuatro nutrientes por alimento son números opcionales entre 0 y 5000. Calorías en kcal y macros en gramos por **porción consumida**. Para valores desconocidos omitir la propiedad o enviar null. El agua usa `mealCode: "agua"` y `waterMl` sin alimentos.
- El cliente sigue enviando los totales de la comida. El servidor conserva esos totales y la fibra global. Evitar sumar el desglose otra vez. El detalle no cambia el cálculo de XP.
- `PUT /api/v1/program/nutrition/log/{mealCode}` recibe `{localDate?, intake}` y reemplaza toda la ingesta. Enviar la lista completa para conservarla. Si se omite, se envía null o se envía una lista vacía, la comida queda sin desglose. Una edición desde una versión anterior puede por tanto borrar los alimentos.
- Mantener `client_request_id` en los reintentos de POST. Cambiar nombres, porciones, orden o nutrientes modifica la huella. Las solicitudes anteriores sin lista mantienen la misma huella.

## Leer después de guardar

POST y PUT mantienen su respuesta de confirmación. Volver a consultar `GET /api/v1/program/me/snapshot` y localizar `todayTasks[].content.nutritionIntakeLogs[]` de la fecha y comida. Cada `NutritionIntakeLogDto` puede incluir `items` con la misma estructura. La consulta se limita al día local que devuelve el snapshot. Esta migración no introduce una ruta de historial por fechas.

Si falta el detalle, mostrar los totales disponibles. Para registros de foto con `foodAnalysisId`, el titular puede consultar `GET /api/v1/FoodAi/analyses/{foodAnalysisId}?language=es`. Etiquetar ese contenido como análisis original. Puede diferir de una edición posterior. Evitar inferir alimentos consumidos a partir del menú del día.

## Vita

Para `record_meal` por alimentos y gramos o por foto, el backend calcula el desglose con Food AI y lo incluye en la propuesta protegida. La tarjeta recibe `campos.items`. Solo se guarda al confirmar la propuesta original. No reenviar campos editados al confirmar. Para corregir una porción pedir una propuesta nueva. Una captura solo con macros conserva el formato anterior sin detalle. La foto de Vita sigue siendo transitoria.

## Despliegue

Aplicar la migración EF `20261213032552_AddNutritionIntakeItems` antes del backend que proyecta la columna nullable `app.nutrition_intake_logs.items` de tipo jsonb. Las filas anteriores conservan null. El rollback de la migración elimina el desglose. Para volver temporalmente al binario anterior es suficiente conservar la columna.
