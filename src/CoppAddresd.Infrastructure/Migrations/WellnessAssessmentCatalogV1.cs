namespace CoppAddresd.Infrastructure.Migrations;

// Catálogo provisional basado en los temas del anexo A v5.1. Una revisión de contenido requiere otra versión.
internal static class WellnessAssessmentCatalogV1
{
    internal const string Sql = """
        INSERT INTO wellness_assessment.catalogs (version) VALUES (1)
        ON CONFLICT (version) DO NOTHING;

        INSERT INTO wellness_assessment.batteries (version, id, position, title_es, title_en) VALUES
            (1, 'safety', 1, 'Seguridad y salud', 'Safety and health'),
            (1, 'physical-capacity', 2, 'Capacidad física', 'Physical capacity'),
            (1, 'nutrition', 3, 'Alimentación', 'Nutrition'),
            (1, 'sleep', 4, 'Sueño', 'Sleep'),
            (1, 'consistency', 5, 'Constancia', 'Consistency'),
            (1, 'stress-and-support', 6, 'Estrés y apoyo', 'Stress and support'),
            (1, 'goal-and-measurements', 7, 'Objetivo y medidas', 'Goal and measurements')
        ON CONFLICT (version, id) DO NOTHING;

        INSERT INTO wellness_assessment.questions
            (version, id, battery_id, position, text_es, text_en, kind, screening_key) VALUES
            (1, 'health-conditions', 'safety', 1, '¿Qué condiciones de salud diagnosticadas te gustaría que se tuvieran en cuenta en tu rutina?', 'What diagnosed health conditions would you like to be taken into account in your routine?', 'text', NULL),
            (1, 'daily-medications', 'safety', 2, '¿Qué medicamentos tomas todos los días? Puedes indicar que no tomas ninguno.', 'What medications do you take every day? You can say you do not take any.', 'text', NULL),
            (1, 'chest-pain-activity', 'safety', 3, '¿Sientes dolor en el pecho cuando haces actividad física?', 'Do you feel pain in your chest when you do physical activity?', 'yes_no', 'parq-chest-activity'),
            (1, 'bone-joint-condition', 'safety', 4, '¿Tienes algún problema de huesos o articulaciones que pueda empeorar si cambias tu actividad física?', 'Do you have a bone or joint problem that could be made worse by a change in your physical activity?', 'yes_no', 'parq-bones'),
            (1, 'pregnancy-breastfeeding', 'safety', 5, '¿Estás embarazada o en periodo de lactancia?', 'Are you pregnant or breastfeeding?', 'yes_no', 'nqs-pregnancy'),
            (1, 'walk-ten-minutes', 'physical-capacity', 1, '¿Puedes caminar diez minutos seguidos a tu ritmo habitual?', 'Can you walk for ten minutes at your usual pace without stopping?', 'yes_no', NULL),
            (1, 'climb-one-floor', 'physical-capacity', 2, '¿Puedes subir un piso por las escaleras sin detenerte?', 'Can you walk up one flight of stairs without stopping?', 'yes_no', NULL),
            (1, 'chair-five-repetitions', 'physical-capacity', 3, '¿Puedes levantarte de una silla cinco veces seguidas sin usar las manos?', 'Can you stand up from a chair five times in a row without using your hands?', 'yes_no', NULL),
            (1, 'weekly-activity-days', 'physical-capacity', 4, 'En una semana habitual, ¿cuántos días haces actividad física?', 'In a typical week, how many days are you physically active?', 'text', NULL),
            (1, 'fruit-and-vegetables', 'nutrition', 1, 'En un día habitual, ¿cuántas porciones de frutas y verduras comes en total?', 'On a typical day, how many servings of fruit and vegetables do you eat in total?', 'text', NULL),
            (1, 'emotional-eating', 'nutrition', 2, 'Cuando quieres celebrar o animarte, ¿con qué frecuencia comes aunque no tengas hambre?', 'When you want to celebrate or cheer yourself up, how often do you eat even when you are not hungry?', 'text', NULL),
            (1, 'sweet-drinks-and-ultraprocessed', 'nutrition', 3, 'En una semana habitual, ¿con qué frecuencia tomas bebidas azucaradas o comes alimentos ultraprocesados?', 'In a typical week, how often do you have sugary drinks or eat ultra-processed foods?', 'text', NULL),
            (1, 'water-intake', 'nutrition', 4, '¿Cuántos vasos de agua tomas en un día habitual?', 'How many glasses of water do you drink on a typical day?', 'text', NULL),
            (1, 'sleep-hours', 'sleep', 1, '¿Cuántas horas duermes en una noche habitual?', 'How many hours do you sleep on a typical night?', 'text', NULL),
            (1, 'wake-rested', 'sleep', 2, '¿Con qué frecuencia te despiertas con sensación de descanso?', 'How often do you wake up feeling rested?', 'text', NULL),
            (1, 'snoring-or-sleepiness', 'sleep', 3, '¿Te han dicho que roncas con frecuencia o sientes mucho sueño durante el día?', 'Have you been told that you often snore, or do you feel very sleepy during the day?', 'yes_no', NULL),
            (1, 'time-available', 'consistency', 1, '¿Cuántos minutos puedes dedicar al día a tus hábitos de bienestar?', 'How many minutes can you set aside each day for your wellness habits?', 'text', NULL),
            (1, 'motivation', 'consistency', 2, '¿Qué te ayuda a empezar una rutina nueva?', 'What helps you get started with a new routine?', 'text', NULL),
            (1, 'confidence', 'consistency', 3, 'Del 1 al 5, ¿qué tanta confianza tienes en poder mantener un hábito nuevo? 1 es poca confianza y 5 es mucha.', 'On a scale of 1 to 5, how confident are you that you can stick with a new habit? 1 means low confidence and 5 means high confidence.', 'text', NULL),
            (1, 'missed-day', 'consistency', 4, 'Cuando un día no cumples lo planeado, ¿qué sueles hacer al día siguiente?', 'When you miss a day, what do you usually do the next day?', 'text', NULL),
            (1, 'stress-level', 'stress-and-support', 1, 'Del 1 al 5, ¿cuánto estrés has sentido durante los últimos siete días? 1 es poco y 5 es mucho.', 'On a scale of 1 to 5, how stressed have you felt over the past seven days? 1 means low stress and 5 means high stress.', 'text', NULL),
            (1, 'stress-and-eating', 'stress-and-support', 2, 'Cuando sientes estrés, ¿cómo cambian tus horarios o cantidades de comida?', 'When you feel stressed, how do your meal times or portions change?', 'text', NULL),
            (1, 'support-network', 'stress-and-support', 3, '¿Con quién puedes contar para apoyarte con tus hábitos de bienestar?', 'Who can you count on to support your wellness habits?', 'text', NULL),
            (1, 'wellness-goal', 'goal-and-measurements', 1, '¿Cuál es tu objetivo principal de bienestar?', 'What is your main wellness goal?', 'text', NULL),
            (1, 'current-measurements', 'goal-and-measurements', 2, 'Si las conoces, ¿cuál es tu peso actual en kg y cuál es tu medida de cintura actual en cm?', 'If you know them, what are your current weight in kg and your current waist measurement in cm?', 'text', NULL),
            (1, 'target-weight', 'goal-and-measurements', 3, '¿Qué peso en kg te gustaría alcanzar? Puedes indicar si no tienes una meta de peso.', 'What weight in kg would you like to reach? You can say if you do not have a weight goal.', 'text', NULL),
            (1, 'goal-reason', 'goal-and-measurements', 4, '¿Por qué es importante para ti este objetivo?', 'Why is this goal important to you?', 'text', NULL)
        ON CONFLICT (version, id) DO NOTHING;
        """;
}
