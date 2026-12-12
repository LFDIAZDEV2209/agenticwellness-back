# Historial de comidas · contrato para Nutrición y Vita

## Lectura disponible hoy

`NutritionIntakeLogDto` aporta la fecha, la comida, los totales registrados y, en algunos registros de foto, `foodAnalysisId`. Con esa referencia, el titular puede consultar `GET /api/v1/FoodAi/analyses/{foodAnalysisId}?language=es`. En `foods[]` se conserva el orden del análisis. Mostrar `name` o `nameEn` según el idioma. La porción estimada en gramos está en `portion.estimatedGrams` si existe. Los nutrientes disponibles están en `nutrition.{calories,protein,carbohydrates,fat,fiber}`. La titularidad se verifica en FoodAiController.GetAnalysis. Para una referencia ausente o ajena el servicio puede devolver 404.

Mostrar el desglose como **Análisis original**. Los totales confirmados de la comida prevalecen tras una edición. No sumar otra vez el análisis a los totales. Si faltan alimentos o falla la consulta, conservar la fecha, la comida y los totales disponibles. No reconstruir alimentos a partir del menú planificado ni presentar la estimación como consumo confirmado.

## Ampliación propuesta, pendiente de aprobación

Para `POST /api/v1/program/nutrition/log` y `PUT /api/v1/program/nutrition/log/{mealCode}`, admitir una lista opcional `intake.items`. Devolverla en cada `NutritionIntakeLogDto` y en `campos.items` de la propuesta Vita. El ejemplo es ficticio.

```json
{"items":[{"name":"Pan integral","quantity":1,"unit":"rebanada","grams":30,"calories":78,"proteinG":3,"carbsG":12,"fatG":2,"fiberG":2}]}
```

- El nombre y la cantidad positiva con su unidad identifican cada porción. Los gramos y nutrientes desconocidos quedan nulos. El agua mantiene su flujo en ml.
- El identificador del registro enlaza los elementos y conserva su orden. Una actualización explícita sustituye el desglose en la misma transacción. Una actualización de totales sin desglose invalida el detalle anterior para evitar presentar datos incoherentes.
- El servidor valida propiedad, cantidades, unidades y totales. La clave de idempotencia incorpora los elementos normalizados. Si hay discrepancias se solicita revisar las porciones antes de guardar.
- Vita propone los alimentos informados o detectados y sus estimaciones. La confirmación persiste solo los elementos aceptados junto al recibo. Una cancelación o propuesta vencida no genera historial. No se conserva la foto transitoria.
- Los registros previos sin detalle mantienen `items` ausente. Nunca rellenar con alimentos de ejemplo. Verificar alta, edición, reintento, acceso entre cuentas y lectura desde otro dispositivo.

Este diseño requiere persistencia por registro y cambios coordinados en el contrato público. No está habilitado en la API.
