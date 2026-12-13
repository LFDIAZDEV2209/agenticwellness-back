# MED-2 · Medicación a demanda

Una pauta a demanda (PRN) autoriza el registro de una toma ya realizada. Solo el personal clínico del ERP con permiso Medications.Manage y acceso al paciente define el medicamento, la cantidad por toma, la unidad, el intervalo mínimo, el máximo de tomas por día y la zona horaria. Ni Vita ni la app calculan cantidades, sugieren cuándo tomar el medicamento o cambian la pauta. Sin una pauta válida, dirigir al profesional.

## Contrato para ios-protocol

Todas las rutas usan JWT y el prefijo `/api/v1`. Se aplica la habilitación de Medicamentos. Las rutas `me` resuelven al titular de la sesión. Identificadores UUID, fechas de calendario ISO, instantes ISO 8601 con zona y claves JSON camelCase.

| Método y ruta | Uso |
|---|---|
| POST `medications/patients/{patientId}/prn` | ERP crea una pauta con clientRequestId, name, dosage, unit, minIntervalMinutes, maxPerDay, timeZone, startDate, endDate opcional y reason opcional. Devuelve la pauta con id. |
| GET `medications/patients/{patientId}/prn` | ERP con Medications.View consulta las pautas vigentes. |
| GET `me/medications/prn` | Pautas vigentes. Lista vacía si no hay pautas. |
| POST `me/medications/prn/{id}/intakes` | Registrar una toma declarada con clientRequestId y occurredAt. Permite reason opcional. La cantidad siempre procede de la pauta. |
| GET `me/medications/prn/intakes` | Historial descendente de las últimas 100 tomas. Cada entrada incluye id, regimenId, name, dosage, unit, occurredAt y reason. |

Conservar clientRequestId en reintentos y generar uno nuevo para otra operación. Actualizar el historial tras recibir el resultado. No mostrar una toma como guardada antes de la confirmación del servidor.

## Persistencia y límites

Dos tablas independientes en app guardan pautas y eventos a demanda. No generan horarios, recordatorios, dosis pendientes ni omisiones. Cada evento referencia la pauta inmutable y al titular. El intervalo se mide entre instantes UTC, también al registrar una toma anterior a otra ya guardada. El máximo usa la fecha de la toma en la zona de la pauta. Los límites son por pauta. La validación ocurre dentro del bloqueo transaccional del paciente, después de comprobar la idempotencia. Cada alta deja una entrada en la auditoría de medicación.

Un conflicto de intervalo o máximo se devuelve sin modificar el historial. Mostrar el mensaje del servidor y sugerir consultar con el médico. La app no propone otra dosis ni otro horario.

## Vita

`record_prn_dose` requiere una declaración explícita de toma y el nombre literal de una única pauta vigente. La propuesta identifica esa pauta y el instante declarado. La tarjeta usa `capture_proposal` y el identificador opaco de la propuesta. Confirmar por la misma ruta JWT o por respuesta explícita en el turno siguiente. Se revalidan titularidad, vigencia, intervalo y máximo al confirmar. La propuesta no escribe una toma.
