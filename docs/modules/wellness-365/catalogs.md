# Catálogos editables del Motor 365 (KAN-154)

Las fichas editoriales de alimentos y ejercicios se guardan en
`app.catalog_motor365_items`. La migración instala 36 alimentos y 26 ejercicios
extraídos de los accesores de la referencia v5.2. La copia de semilla de la
migración conserva los números, los textos, las guías y las semanas originales.
Los ejercicios de referencia calculan su duración por sesión y dejan vacíos
los campos editoriales sin equivalente en v5.2.

## Contrato HTTP

La base es `/api/v1/erp/motor365/catalogs/{kind}/items`. El JWT de ERP requiere
el rol `clinical_admin`, igual que la creación de borradores clínicos del motor.
`kind` acepta `food-catalog` o `exercise-catalog`.

| Método y sufijo | Resultado |
| --- | --- |
| `GET` | Lista ordenada por código. `limit` vale 20 por defecto y admite 1 a 100. Para continuar, enviar `next` como `after`. |
| `GET /{code}` | Ficha, versión y fecha de actualización. |
| `POST /{code}` | Crea la versión 1. Devuelve 201 con `Location`. |
| `PUT /{code}` | Recibe `{ expectedVersion, content }`. Aumenta la versión cuando cambia el contenido. |
| `DELETE /{code}?expectedVersion=N` | Elimina una ficha disponible para borrado y devuelve 204. |
| `POST /{code}/preview` | Evalúa el contenido propuesto sin escribir. |

El código es estable y distingue la ficha dentro de cada catálogo. Usa de 1 a
60 caracteres ASCII en minúsculas, dígitos, guion o guion bajo, y comienza con
una letra o un dígito. La API responde 400 a contenido inválido, 404 a ficha
inexistente y 409 a un código duplicado, una versión desactualizada o una ficha
referenciada. Se protegen los códigos que usa la referencia del motor y los
que aparecen en cualquier borrador o publicación conservados, incluidos los
revocados. Las publicaciones guardan el contenido que usó el plan.

La ficha de alimento recibe `{ food: { nutrition, alternativeFor } }`.
`nutrition` incluye `es`, `en`, `kcal`, `protein`, `carbs`, `fat`,
`group`, `unitGrams`, `unitEs`, `unitEn` y los opcionales `fiberG`,
`vegetarian`, `dairyFree` y `maxGrams`. Los valores nutricionales son por
100 g. El alimento nuevo declara un código de referencia del mismo grupo en
`alternativeFor`. Se valida el rango y la coherencia energética de los macros,
la fibra, el límite de porción y la compatibilidad con las plantillas dietarias.

La ficha de ejercicio recibe `{ exercise: { exercise, pattern, unlockWeek,
durationMinutes, contraindications, mediaId } }`. El objeto interior sigue el
contrato de contenido `definition`, `guide`, `description` y `slotOf`.
La guía incluye nombre y técnica en español e inglés. Un ejercicio nuevo
requiere patrón, duración editorial y `slotOf` de referencia. Conserva el tipo,
impacto, nivel mínimo y semana de desbloqueo de esa ranura. `mediaId` puede
vincular un recurso existente. El código de alimento base y la ranura de
ejercicio quedan fijos al crear la ficha.

La vista previa usa la misma validación que la edición y proyecta 365 días
sintéticos con la ficha propuesta sobre v5.2. Devuelve `evaluatedDays`,
`changedDays`, `daysUsingItem` y `firstChangedDay`. La comparación incluye
las opciones del menú o la sesión guiada. Los resultados dependen del perfil
sintético y las demás fichas de referencia.

## Persistencia y auditoría

La clave primaria `(kind, code)` impide colisiones y soporta el listado por
cursor. La colación `C` conserva el orden de los códigos ASCII. El índice
`IX_catalog_motor365_items_media_id` sirve para comprobar la FK restrictiva de
medios cuando se elimina un recurso. El bloqueo de borrado filtra los
borradores por `content_kind` con el prefijo del índice existente y comprueba
la clave en el JSON del catálogo. Las mutaciones usan la transacción
serializable del Motor 365 y el token de concurrencia de la ficha.

El trigger `catalog_motor365_items_audit` registra alta, edición y borrado en
`audit.activity_logs` con el actor del JWT, el código y los estados previo y
posterior. El tipo de catálogo forma parte de esos estados. La semilla se
registra con actor `SYSTEM`. El rollback elimina la tabla editorial y conserva
las entradas de auditoría.

## Activación

La fase A entrega la edición, la validación y la vista previa. El cálculo
activo conserva su fuente actual. La fase B debe probar con PostgreSQL que
una generación a partir de la semilla tiene los mismos bytes que v5.2 y
reutilizar la selección y la revisión clínica de los paquetes de contenido.
