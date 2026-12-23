using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Entities.FoodAi;
using CoppAddresd.Domain.Entities.HealthTests;
using CoppAddresd.Domain.Entities.ProgramProgress;
using CoppAddresd.Domain.Wellness365;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Infrastructure.Persistence;

/// <summary>
/// DbContext principal. El activity log se mapea al schema <c>audit</c>,
/// los perfiles de la app móvil al schema <c>app</c>, las entidades del
/// ERP al schema <c>erp</c> y el módulo de agentes al schema <c>agents</c>.
/// El schema <c>public</c> queda reservado.
/// </summary>
public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Motor365Person> Motor365People => Set<Motor365Person>();
    public DbSet<Motor365Consent> Motor365Consents => Set<Motor365Consent>();
    public DbSet<Motor365Screening> Motor365Screenings => Set<Motor365Screening>();
    public DbSet<Motor365DailyLog> Motor365DailyLogs => Set<Motor365DailyLog>();
    public DbSet<Motor365EngineParams> Motor365EngineParams => Set<Motor365EngineParams>();
    public DbSet<Motor365PlanSnapshot> Motor365PlanSnapshots => Set<Motor365PlanSnapshot>();
    public DbSet<Motor365EngineEvent> Motor365EngineEvents => Set<Motor365EngineEvent>();
    public DbSet<Motor365PauseDay> Motor365PauseDays => Set<Motor365PauseDay>();
    public DbSet<Motor365PaceChange> Motor365PaceChanges => Set<Motor365PaceChange>();
    public DbSet<Motor365AuditLog> Motor365AuditLog => Set<Motor365AuditLog>();
    public DbSet<Motor365ProfessionalReview> Motor365ProfessionalReviews => Set<Motor365ProfessionalReview>();

    public DbSet<NutritionCycle> NutritionCycles => Set<NutritionCycle>();
    public DbSet<NutritionIntakeDayReview> NutritionIntakeDayReviews => Set<NutritionIntakeDayReview>();
    public DbSet<NutritionIntakeRequest> NutritionIntakeRequests => Set<NutritionIntakeRequest>();
    public DbSet<NutritionDraftReservation> NutritionDraftReservations => Set<NutritionDraftReservation>();
    public DbSet<NutritionFoodItem> NutritionFoodItems => Set<NutritionFoodItem>();
    public DbSet<NutritionPrescriptionEvent> NutritionPrescriptionEvents => Set<NutritionPrescriptionEvent>();
    public DbSet<NutritionPrescription> NutritionPrescriptions => Set<NutritionPrescription>();
    public DbSet<NutritionPrescriptionMeal> NutritionPrescriptionMeals => Set<NutritionPrescriptionMeal>();
    public DbSet<NutritionPrescriptionItem> NutritionPrescriptionItems => Set<NutritionPrescriptionItem>();
    public DbSet<ActivityLog> ActivityLogs => Set<ActivityLog>();
    public DbSet<WelcomeEmailFinalization> WelcomeEmailFinalizations => Set<WelcomeEmailFinalization>();
    public DbSet<PatientProfile> PatientProfiles => Set<PatientProfile>();
    public DbSet<PatientAiBrief> PatientAiBriefs => Set<PatientAiBrief>();
    public DbSet<PatientDailyMetric> PatientDailyMetrics => Set<PatientDailyMetric>();
    public DbSet<DeviceToken> DeviceTokens => Set<DeviceToken>();
    public DbSet<ChatMessageReport> ChatMessageReports => Set<ChatMessageReport>();
    public DbSet<PatientProfessionalAssignment> PatientProfessionalAssignments =>
        Set<PatientProfessionalAssignment>();
    public DbSet<Insurer> Insurers => Set<Insurer>();
    public DbSet<Allergen> Allergens => Set<Allergen>();
    public DbSet<Icd10Code> Icd10Codes => Set<Icd10Code>();
    public DbSet<Medication> Medications => Set<Medication>();
    public DbSet<PatientDiagnosis> PatientDiagnoses => Set<PatientDiagnosis>();
    public DbSet<PatientMedication> PatientMedications => Set<PatientMedication>();
    public DbSet<PatientAllergy> PatientAllergies => Set<PatientAllergy>();
    public DbSet<VitalSign> VitalSigns => Set<VitalSign>();
    public DbSet<Country> Countries => Set<Country>();
    public DbSet<State> States => Set<State>();
    public DbSet<City> Cities => Set<City>();
    public DbSet<PostalCode> PostalCodes => Set<PostalCode>();
    public DbSet<BloodType> BloodTypes => Set<BloodType>();
    public DbSet<DocumentType> DocumentTypes => Set<DocumentType>();
    public DbSet<Ethnicity> Ethnicities => Set<Ethnicity>();
    public DbSet<Employee> Employees => Set<Employee>();
    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<Clinic> Clinics => Set<Clinic>();
    public DbSet<Location> Locations => Set<Location>();
    public DbSet<ProfessionalType> ProfessionalTypes => Set<ProfessionalType>();
    public DbSet<Specialty> Specialties => Set<Specialty>();
    public DbSet<Professional> Professionals => Set<Professional>();
    public DbSet<EmployeeClinic> EmployeeClinics => Set<EmployeeClinic>();
    public DbSet<ProfessionalLocation> ProfessionalLocations => Set<ProfessionalLocation>();
    public DbSet<ProfessionalSpecialty> ProfessionalSpecialties => Set<ProfessionalSpecialty>();
    public DbSet<ProfessionalTypeSpecialty> ProfessionalTypeSpecialties =>
        Set<ProfessionalTypeSpecialty>();
    public DbSet<ProfessionalLicense> ProfessionalLicenses => Set<ProfessionalLicense>();

    public DbSet<ProfessionalSchedule> ProfessionalSchedules => Set<ProfessionalSchedule>();

    public DbSet<MediaItem> MediaItems => Set<MediaItem>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentCategory> DocumentCategories => Set<DocumentCategory>();
    public DbSet<ClinicalDocumentType> ClinicalDocumentTypes => Set<ClinicalDocumentType>();

    public DbSet<AgentType> AgentTypes => Set<AgentType>();
    public DbSet<AgentTypeVersion> AgentTypeVersions => Set<AgentTypeVersion>();
    public DbSet<KnowledgeBase> KnowledgeBases => Set<KnowledgeBase>();
    public DbSet<AgentDocument> AgentDocuments => Set<AgentDocument>();
    public DbSet<AgentInstance> AgentInstances => Set<AgentInstance>();

    public DbSet<Product> Products => Set<Product>();
    public DbSet<InventoryEntry> InventoryEntries => Set<InventoryEntry>();
    public DbSet<InventoryEntryLine> InventoryEntryLines => Set<InventoryEntryLine>();
    public DbSet<InventoryExit> InventoryExits => Set<InventoryExit>();
    public DbSet<InventoryExitLine> InventoryExitLines => Set<InventoryExitLine>();
    public DbSet<InventoryMovement> InventoryMovements => Set<InventoryMovement>();
    public DbSet<StoreItem> StoreItems => Set<StoreItem>();
    public DbSet<InventoryDailyMetric> InventoryDailyMetrics => Set<InventoryDailyMetric>();
    public DbSet<LegalDocument> LegalDocuments => Set<LegalDocument>();
    public DbSet<LegalDocumentVersion> LegalDocumentVersions => Set<LegalDocumentVersion>();
    public DbSet<LegalDocumentAcceptance> LegalDocumentAcceptances => Set<LegalDocumentAcceptance>();

    // Wellness — Centro de Bienestar
    public DbSet<NutritionPlan> NutritionPlans => Set<NutritionPlan>();
    public DbSet<NutritionPlanReviewEvent> NutritionPlanReviewEvents => Set<NutritionPlanReviewEvent>();
    public DbSet<NutritionPlanDay> NutritionPlanDays => Set<NutritionPlanDay>();
    public DbSet<ExerciseRoutine> ExerciseRoutines => Set<ExerciseRoutine>();
    public DbSet<RoutineExercise> RoutineExercises => Set<RoutineExercise>();
    public DbSet<RoutineAssignment> RoutineAssignments => Set<RoutineAssignment>();
    public DbSet<NutritionPlanAssignment> NutritionPlanAssignments =>
        Set<NutritionPlanAssignment>();

    // Clinical Measurements — Mediciones clínicas
    public DbSet<UnitOfMeasure> UnitOfMeasures => Set<UnitOfMeasure>();
    public DbSet<MeasurementMetric> MeasurementMetrics => Set<MeasurementMetric>();
    public DbSet<MeasurementReferenceRange> MeasurementReferenceRanges =>
        Set<MeasurementReferenceRange>();
    public DbSet<Encounter> Encounters => Set<Encounter>();
    public DbSet<ClinicalMeasurement> ClinicalMeasurements => Set<ClinicalMeasurement>();
    public DbSet<VitaWriteReceipt> VitaWriteReceipts => Set<VitaWriteReceipt>();
    public DbSet<PlanSafetyRule> PlanSafetyRules => Set<PlanSafetyRule>();
    public DbSet<BiometriaDailyMetric> BiometriaDailyMetrics => Set<BiometriaDailyMetric>();

    // Food AI — Nutrición (schema foodai)
    public DbSet<Food> Foods => Set<Food>();
    public DbSet<FoodNutrition> FoodNutritionEntries => Set<FoodNutrition>();
    public DbSet<FoodAlias> FoodAliases => Set<FoodAlias>();

    // Food AI — Análisis y feedback (schema foodai)
    public DbSet<FoodAnalysis> FoodAnalyses => Set<FoodAnalysis>();
    public DbSet<FoodAnalysisItem> FoodAnalysisItems => Set<FoodAnalysisItem>();
    public DbSet<FoodAnalysisFeedback> FoodAnalysisFeedbacks => Set<FoodAnalysisFeedback>();

    // Health Tests — Tests de Salud (catálogo versionado + ejecución)
    public DbSet<HealthTestInstrument> HealthTestInstruments => Set<HealthTestInstrument>();
    public DbSet<HealthTestVersion> HealthTestVersions => Set<HealthTestVersion>();
    public DbSet<HealthTestQuestion> HealthTestQuestions => Set<HealthTestQuestion>();
    public DbSet<HealthTestAnswerOption> HealthTestAnswerOptions => Set<HealthTestAnswerOption>();
    public DbSet<HealthTestScoreRange> HealthTestScoreRanges => Set<HealthTestScoreRange>();
    public DbSet<HealthTestBattery> HealthTestBatteries => Set<HealthTestBattery>();
    public DbSet<HealthTestBatteryItem> HealthTestBatteryItems => Set<HealthTestBatteryItem>();
    public DbSet<HealthTestBatteryAssignment> HealthTestBatteryAssignments =>
        Set<HealthTestBatteryAssignment>();
    public DbSet<HealthTestAssignment> HealthTestAssignments => Set<HealthTestAssignment>();
    public DbSet<HealthTestEvaluation> HealthTestEvaluations => Set<HealthTestEvaluation>();
    public DbSet<HealthTestResponse> HealthTestResponses => Set<HealthTestResponse>();
    public DbSet<HealthTestResult> HealthTestResults => Set<HealthTestResult>();
    public DbSet<HealthTestIndicatorDef> HealthTestIndicatorDefs => Set<HealthTestIndicatorDef>();
    public DbSet<HealthTestAlertRule> HealthTestAlertRules => Set<HealthTestAlertRule>();
    public DbSet<HealthTestAlert> HealthTestAlerts => Set<HealthTestAlert>();
    public DbSet<HealthTestComment> HealthTestComments => Set<HealthTestComment>();
    public DbSet<HealthTestDailyMetric> HealthTestDailyMetrics => Set<HealthTestDailyMetric>();
    public DbSet<HealthTestGeoRollup> HealthTestGeoRollups => Set<HealthTestGeoRollup>();

    // Health Tests — Notificaciones a pacientes por alertas (SPEC A13)
    public DbSet<HealthTestNotificationTemplate> HealthTestNotificationTemplates =>
        Set<HealthTestNotificationTemplate>();
    public DbSet<HealthTestNotificationTemplateVersion> HealthTestNotificationTemplateVersions =>
        Set<HealthTestNotificationTemplateVersion>();
    public DbSet<HealthTestNotification> HealthTestNotifications => Set<HealthTestNotification>();

    // Program Progress — Módulo de progreso
    public DbSet<ProgramTemplate> ProgramTemplates => Set<ProgramTemplate>();
    public DbSet<WeeklyDayTemplate> WeeklyDayTemplates => Set<WeeklyDayTemplate>();
    public DbSet<ProgramEnrollment> ProgramEnrollments => Set<ProgramEnrollment>();
    public DbSet<ProgramAssignmentRecovery> ProgramAssignmentRecoveries => Set<ProgramAssignmentRecovery>();
    public DbSet<ProgramAssignmentNotice> ProgramAssignmentNotices => Set<ProgramAssignmentNotice>();
    public DbSet<ProgramCondition> ProgramConditions => Set<ProgramCondition>();
    public DbSet<ProgramAssignmentRule> ProgramAssignmentRules => Set<ProgramAssignmentRule>();
    public DbSet<ProgramAssignmentRecommendation> ProgramAssignmentRecommendations => Set<ProgramAssignmentRecommendation>();

    public DbSet<ProgramWeek> ProgramWeeks => Set<ProgramWeek>();
    public DbSet<DailyCheckIn> DailyCheckIns => Set<DailyCheckIn>();
    public DbSet<TaskCompletion> TaskCompletions => Set<TaskCompletion>();
    public DbSet<XpLedgerEntry> XpLedgerEntries => Set<XpLedgerEntry>();
    public DbSet<StreakState> StreakStates => Set<StreakState>();
    public DbSet<StreakFreeze> StreakFreezes => Set<StreakFreeze>();
    public DbSet<AdaptationRecommendation> AdaptationRecommendations =>
        Set<AdaptationRecommendation>();
    public DbSet<EmotionalRecord> EmotionalRecords => Set<EmotionalRecord>();
    public DbSet<XpRule> XpRules => Set<XpRule>();
    public DbSet<ProgramDailyMetric> ProgramDailyMetrics => Set<ProgramDailyMetric>();
    public DbSet<ProgramControl> ProgramControls => Set<ProgramControl>();

    // Program Progress — Scores
    public DbSet<HealthScoreWeight> HealthScoreWeights => Set<HealthScoreWeight>();
    public DbSet<ClinicalBaseline> ClinicalBaselines => Set<ClinicalBaseline>();
    public DbSet<HealthScore> HealthScores => Set<HealthScore>();
    public DbSet<TransformationScore> TransformationScores => Set<TransformationScore>();

    // Program Progress — Revisiones clínicas de XP (SPEC §15)
    public DbSet<ClinicalXpReview> ClinicalXpReviews => Set<ClinicalXpReview>();

    // Program Progress — Hábitos de alimentación/hidratación (SPEC §18)
    public DbSet<HabitTemplate> HabitTemplates => Set<HabitTemplate>();
    public DbSet<HabitCheck> HabitChecks => Set<HabitCheck>();

    // Program Progress — Intake nutricional enriquecido (SPEC nutrition-intake-adherence)
    public DbSet<NutritionIntakeLog> NutritionIntakeLogs => Set<NutritionIntakeLog>();

    // Program Progress — Notificaciones gamificadas (SPEC §20)
    public DbSet<AppNotification> AppNotifications => Set<AppNotification>();
    public DbSet<CoppAddresd.Domain.Entities.VitaProactive.VitaProactivePreference> VitaProactivePreferences =>
        Set<CoppAddresd.Domain.Entities.VitaProactive.VitaProactivePreference>();
    public DbSet<CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveEvent> VitaProactiveEvents =>
        Set<CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveEvent>();

    // Notificaciones internas (F2): dedupe persistente por dedupeKey
    public DbSet<NotificationDedupeKey> NotificationDedupeKeys => Set<NotificationDedupeKey>();

    // Program Progress — Debilidades del paciente (SPEC §21, "Paso 7c")
    public DbSet<Weakness> Weaknesses => Set<Weakness>();

    // Program Progress — Intervenciones derivadas de debilidades (SPEC §22, "Paso 7d")
    public DbSet<Intervention> Interventions => Set<Intervention>();

    // SOS real — alertas del botón de pánico (change sos-panic-real)
    public DbSet<SosWhatsAppDelivery> SosWhatsAppDeliveries => Set<SosWhatsAppDelivery>();
    public DbSet<SosAlert> SosAlerts => Set<SosAlert>();
    public DbSet<SosAlertRecipient> SosAlertRecipients => Set<SosAlertRecipient>();
    public DbSet<AssessmentProfileInsight> AssessmentProfileInsights => Set<AssessmentProfileInsight>();

    public DbSet<RxTermsProduct> RxTermsProducts => Set<RxTermsProduct>();
    public DbSet<MedicationTreatment> MedicationTreatments => Set<MedicationTreatment>();
    public DbSet<MedicationRegimen> MedicationRegimens => Set<MedicationRegimen>();
    public DbSet<MedicationScheduleSlot> MedicationScheduleSlots => Set<MedicationScheduleSlot>();
    public DbSet<MedicationDose> MedicationDoses => Set<MedicationDose>();
    public DbSet<MedicationIntakeEvent> MedicationIntakeEvents => Set<MedicationIntakeEvent>();
    public DbSet<MedicationTreatmentStatusEvent> MedicationTreatmentStatusEvents => Set<MedicationTreatmentStatusEvent>();
    public DbSet<MedicationPatientState> MedicationPatientStates => Set<MedicationPatientState>();
    public DbSet<MedicationDoseOperation> MedicationDoseOperations => Set<MedicationDoseOperation>();
    public DbSet<PatientModuleAccess> PatientModuleAccess => Set<PatientModuleAccess>();

    public DbSet<MedicationSupply> MedicationSupplies => Set<MedicationSupply>();
    public DbSet<MedicationStockMovement> MedicationStockMovements => Set<MedicationStockMovement>();
    public DbSet<MedicationEffectReport> MedicationEffectReports => Set<MedicationEffectReport>();
    public DbSet<MedicationEffectFollowUp> MedicationEffectFollowUps => Set<MedicationEffectFollowUp>();
    public DbSet<MedicationMonitoringAlert> MedicationMonitoringAlerts => Set<MedicationMonitoringAlert>();
    public DbSet<MedicationAlertFollowUp> MedicationAlertFollowUps => Set<MedicationAlertFollowUp>();
    public DbSet<MedicationMonitoringOperation> MedicationMonitoringOperations => Set<MedicationMonitoringOperation>();
    public DbSet<MedicationAuditEntry> MedicationAuditEntries => Set<MedicationAuditEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<WelcomeEmailFinalization>(b =>
        {
            b.ToTable("welcome_email_finalizations", "erp");
            b.HasKey(x => x.UserId);
            b.Property(x => x.UserId).HasColumnName("user_id");
            b.Property(x => x.InvitationId).HasColumnName("invitation_id").IsConcurrencyToken();
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.CompletedAt).HasColumnName("completed_at");
            b.Property(x => x.NextAttemptAt).HasColumnName("next_attempt_at");
            b.Property(x => x.Attempts).HasColumnName("attempts");
            b.HasIndex(x => x.NextAttemptAt).HasFilter("completed_at IS NULL");
        });
    }
}
