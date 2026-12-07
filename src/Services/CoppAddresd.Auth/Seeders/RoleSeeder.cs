using CoppAddresd.Auth.Constants;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Auth.Seeders;

/// <summary>
/// Siembra los roles del ERP por contexto (OrganizationAdmin, ClinicAdmin,
/// ClinicalDirector, Professional, Nurse, Receptionist, CareCoordinator,
/// Finance, Auditor) con sus permisos por defecto. El rol Admin
/// (global) se maneja en <see cref="AdminSeeder"/> con todos los permisos.
/// Estos roles se asignan a usuarios con scope (clínica/organización) vía las
/// asignaciones scoped; los permisos aquí definidos son la base editable por
/// el administrador desde la UI.
///
/// Convención de escalabilidad: roles FUNCIONALES por capacidad, no por
/// profesión. Los roles clínicos legado Physician/Nutritionist/Psychologist
/// y el alias funcional Coordinator se eliminan en cada arranque: sus
/// holders se convierten al rol consolidado correspondiente (Professional
/// o CareCoordinator) y luego se borra el rol (cascade limpia asignaciones).
/// Un tipo de profesional o especialidad nueva NUNCA exige un rol nuevo.
/// </summary>
public static class RoleSeeder
{
    /// <summary>
    /// Permisos de módulos administrativos (inventario, tienda, contenido,
    /// auditoría y configuraciones del sistema): los roles clínicos NO los
    /// tienen (mínimo privilegio); los roles staff/admin sí, para conservar el
    /// acceso actual a los módulos.
    /// </summary>
    private static readonly string[] ModuleAdminPermissions =
    [
        PermissionCodes.InventoryView,
        PermissionCodes.StoreView,
        PermissionCodes.StoreManage,
        PermissionCodes.MediaView,
        PermissionCodes.AuditView,
        PermissionCodes.SystemAdminSettings,
    ];

    /// <summary>
    /// Gestión editorial de la biblioteca de medios (podcasts del programa de
    /// 83 días): ClinicalDirector crea/edita/publica/archiva; la eliminación
    /// física (<c>Media.Delete</c>) queda reservada al Admin. El rol
    /// Professional solo recibe <c>Media.View</c> (directo, ver DefaultRoles).
    /// </summary>
    private static readonly string[] MediaManagementPermissions =
    [
        PermissionCodes.MediaView,
        PermissionCodes.MediaCreate,
        PermissionCodes.MediaEdit,
        PermissionCodes.MediaPublish,
        PermissionCodes.MediaArchive,
    ];

    /// <summary>Recetario (solo pacientes del ámbito propio del profesional).</summary>
    private static readonly string[] PrescriberPermissions =
    [
        PermissionCodes.PrescriptionsView,
        PermissionCodes.PrescriptionsCreate,
    ];

    /// <summary>
    /// Defaults revocados por convención: códigos que dejaron de ser parte del
    /// rol por defecto y deben retirarse de asignaciones existentes (idempotente).
    /// Solo se revocan estos códigos explícitos; nunca toca asignaciones manuales
    /// de otros permisos.
    /// </summary>
    private static readonly (string Role, string[] Codes)[] RevokedDefaults =
    [
        ("Physician", [PermissionCodes.PatientsView, PermissionCodes.ProfessionalsView]),
        ("Nutritionist", [PermissionCodes.PatientsView, PermissionCodes.ProfessionalsView]),
        ("Psychologist", [PermissionCodes.PatientsView, PermissionCodes.ProfessionalsView]),
        ("Nurse", [PermissionCodes.PatientsView, PermissionCodes.ProfessionalsView]),
    ];

    /// <summary>
    /// Roles legado a eliminar en cada arranque: aliases de roles clínicos
    /// por profesión (Physician/Nutritionist/Psychologist) y el alias funcional
    /// Coordinator. Sus holders se convierten al rol consolidado correspondiente
    /// antes de borrar el rol (cascade limpia UserRoles, RolePermissions,
    /// ScopedRoleAssignments).
    /// </summary>
    private static readonly string[] LegacyRolesToDelete =
    [
        "Physician",
        "Nutritionist",
        "Psychologist",
        "Coordinator",
        "clinical_admin",
        "OrganizationAdmin",
        "ClinicAdmin",
        "ClinicalDirector",
        "Professional",
        "NutritionReviewer",
        "Nurse",
        "Receptionist",
        "CareCoordinator",
        "Finance",
    ];

    /// <summary>
    /// Conversión de roles legado: cada rol legado se mapea al rol consolidado
    /// al que se transfieren sus holders.
    /// </summary>
    private static readonly Dictionary<string, string> LegacyConversionMap = new()
    {
        ["Physician"] = "coach",
        ["Nutritionist"] = "coach",
        ["Psychologist"] = "coach",
        ["Coordinator"] = "coach",
        ["clinical_admin"] = "Admin",
        ["OrganizationAdmin"] = "Admin",
        ["ClinicAdmin"] = "Admin",
        ["ClinicalDirector"] = "Admin",
        ["Professional"] = "coach",
        ["NutritionReviewer"] = "content_reviewer",
        ["Nurse"] = "coach",
        ["Receptionist"] = "coach",
        ["CareCoordinator"] = "coach",
        ["Finance"] = "Auditor",
    };

    /// <summary>
    /// Nombres de todos los roles de sistema (Admin + DefaultRoles).
    /// Se marcan IsSystem de forma idempotente al sembrar (también en BD
    /// existentes), protegiéndolos de renombrado/eliminación accidental.
    /// Los roles legado (Physician/Nutritionist/Psychologist/Coordinator)
    /// se eliminan en cada arranque y no forman parte de este set.
    /// </summary>
    private static readonly string[] SystemRoleNames =
    [
        "Admin",
        "OrganizationAdmin",
        "ClinicAdmin",
        "ClinicalDirector",
        "Professional",
        "NutritionReviewer",
        "Nurse",
        "Receptionist",
        "CareCoordinator",
        "Finance",
        "Auditor",
        "clinical_admin",
        "coach",
        "content_reviewer",
    ];

    public static async Task SeedAsync(
        AuthDbContext dbContext,
        ILogger logger,
        CancellationToken ct = default
    )
    {
        logger.LogInformation("Seeding organizational roles...");

        foreach (var (roleName, description, permissionCodes) in DefaultRoles)
        {
            var role = await dbContext.Roles.FirstOrDefaultAsync(r => r.Name == roleName, ct);

            if (role is null)
            {
                role = new ApplicationRole
                {
                    Name = roleName,
                    // Identity resuelve roles por nombre NORMALIZADO en
                    // AddToRoleAsync/FindByNameAsync; al crearlos vía DbContext
                    // (sin RoleManager) hay que normalizarlos explícitamente.
                    NormalizedName = roleName.ToUpperInvariant(),
                    Description = description,
                    IsActive = true,
                    IsSystem = true,
                    CreatedAt = DateTime.UtcNow,
                };
                dbContext.Roles.Add(role);
                await dbContext.SaveChangesAsync(ct);
                logger.LogInformation("Rol creado: {Role}", roleName);
            }

            // La matriz es exacta en sus capacidades, también sobre roles ya sembrados.
            // El resto de permisos administrativos conserva su configuración existente.
            var codes = permissionCodes;
            if (roleName == "Auditor")
            {
                await dbContext.RolePermissions.Where(rp => rp.RoleId == role.Id
                    && !codes.Contains(rp.Permission.Code)).ExecuteDeleteAsync(ct);
            }
            if (roleName is "ClinicalDirector" or "NutritionReviewer" or "CareCoordinator")
            {
                codes = permissionCodes.Except(WellbeingRolePermissions.ManagedCodes)
                    .Concat(WellbeingRolePermissions.ForRole(roleName)).Distinct().ToArray();
                await dbContext.RolePermissions.Where(rp => rp.RoleId == role.Id
                    && WellbeingRolePermissions.ManagedCodes.Contains(rp.Permission.Code)
                    && !codes.Contains(rp.Permission.Code)).ExecuteDeleteAsync(ct);
            }

            codes = roleName switch
            {
                "Professional" or "Nurse" => [.. codes, PermissionCodes.ProgramFollowUpView, PermissionCodes.ProgramFollowUpManage,
                    PermissionCodes.ProgramExerciseSessionView, PermissionCodes.ProgramExerciseSessionManage],
                "ClinicalDirector" => [.. codes, PermissionCodes.ProgramFollowUpView, PermissionCodes.ProgramExerciseSessionView],
                _ => codes,
            };

            // Permisos por defecto (idempotente): solo agrega los que faltan.
            var assignedIds = await dbContext
                .RolePermissions.Where(rp => rp.RoleId == role.Id)
                .Select(rp => rp.PermissionId)
                .ToListAsync(ct);

            var permissionIds = await dbContext
                .Permissions.Where(p => codes.Contains(p.Code))
                .Select(p => new { p.Id, p.Code })
                .ToListAsync(ct);

            var toAssign = permissionIds
                .Where(p => !assignedIds.Contains(p.Id))
                .Select(p => new RolePermission { RoleId = role.Id, PermissionId = p.Id })
                .ToList();

            if (toAssign.Count > 0)
            {
                dbContext.RolePermissions.AddRange(toAssign);
                await dbContext.SaveChangesAsync(ct);
                logger.LogInformation(
                    "Rol {Role}: asignados {Count} permisos por defecto",
                    roleName,
                    toAssign.Count
                );
            }
        }

        // Revocación de defaults (idempotente): aplica solo a los códigos
        // declarados en RevokedDefaults, para que el cambio de convención
        // (p. ej. Patients.View → Patients.ViewOwn) se refleje en BD existentes.
        foreach (var (roleName, codes) in RevokedDefaults)
        {
            var role = await dbContext
                .Roles.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Name == roleName, ct);
            if (role is null)
            {
                continue;
            }

            var revoked = await dbContext
                .RolePermissions.Where(rp =>
                    rp.RoleId == role.Id && codes.Contains(rp.Permission.Code)
                )
                .ExecuteDeleteAsync(ct);

            if (revoked > 0)
            {
                logger.LogInformation(
                    "Rol {Role}: revocados {Count} permisos por convención de defaults",
                    roleName,
                    revoked
                );
            }
        }

        // Limpieza idempotente de roles legado: para cada rol legado,
        // transferir sus holders al rol consolidado correspondiente y
        // luego eliminar el rol (cascade limpia asignaciones).
        await CleanupLegacyRolesAsync(dbContext, logger, ct);

        // Marcado IsSystem (idempotente): protege los roles de sistema del
        // renombrado/eliminación accidental, incluso en BD existentes.
        var systemMarked = await dbContext
            .Roles.Where(r => SystemRoleNames.Contains(r.Name) && !r.IsSystem)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsSystem, true), ct);
        if (systemMarked > 0)
        {
            logger.LogInformation("Roles marcados como IsSystem: {Count}", systemMarked);
        }

        // Backfill idempotente de NormalizedName: versiones previas del seeder
        // creaban roles vía DbContext sin normalizar, y sin NormalizedName el
        // lookup de Identity (AddToRoleAsync/FindByNameAsync) falla con
        // "Role X does not exist". Solo completa los que falten.
        var normalizedBackfill = await dbContext
            .Roles.Where(r => r.NormalizedName == null)
            .ExecuteUpdateAsync(
                s => s.SetProperty(r => r.NormalizedName, r => r.Name!.ToUpper()),
                ct
            );
        if (normalizedBackfill > 0)
        {
            logger.LogInformation(
                "Roles con NormalizedName completado: {Count}",
                normalizedBackfill
            );
        }
    }

    /// <summary>
    /// Limpieza idempotente de roles legado: para cada rol en LegacyRolesToDelete,
    /// transfiere sus holders al rol consolidado correspondiente (Professional o
    /// CareCoordinator) y luego elimina el rol. Si el rol legado no existe, se
    /// omite. Si el rol destino no existe, se crea (idempotente — DefaultRoles
    /// lo crea antes, pero salvaguarda por si el orden cambia).
    /// </summary>
    private static async Task CleanupLegacyRolesAsync(
        AuthDbContext dbContext,
        ILogger logger,
        CancellationToken ct
    )
    {
        foreach (var legacyName in LegacyRolesToDelete)
        {
            if (!LegacyConversionMap.TryGetValue(legacyName, out var targetName))
            {
                continue;
            }

            var legacyRole = await dbContext.Roles.FirstOrDefaultAsync(
                r => r.Name == legacyName,
                ct
            );
            if (legacyRole is null)
            {
                continue; // No existe → nada que limpiar.
            }

            // Obtener el rol destino (Professional o CareCoordinator).
            var targetRole = await dbContext.Roles.FirstOrDefaultAsync(
                r => r.Name == targetName,
                ct
            );
            if (targetRole is null)
            {
                // Crear el rol destino si no existe (raro, pero seguro).
                targetRole = new ApplicationRole
                {
                    Name = targetName,
                    NormalizedName = targetName.ToUpperInvariant(),
                    Description = "Rol consolidado (auto-creado durante limpieza legado)",
                    IsActive = true,
                    IsSystem = true,
                    CreatedAt = DateTime.UtcNow,
                };
                dbContext.Roles.Add(targetRole);
                await dbContext.SaveChangesAsync(ct);
            }

            // Holders globales y scoped: ambos pasan al rol global destino.
            var globalHolderIds = await dbContext
                .UserRoles.Where(ur => ur.RoleId == legacyRole.Id)
                .Select(ur => ur.UserId)
                .ToListAsync(ct);
            var scopedHolderIds = await dbContext
                .ScopedRoleAssignments.Where(sr => sr.RoleId == legacyRole.Id)
                .Select(sr => sr.UserId)
                .ToListAsync(ct);
            var holderIds = globalHolderIds.Concat(scopedHolderIds).Distinct().ToList();

            var convertedCount = 0;
            foreach (var userId in holderIds)
            {
                // Verificar si el usuario ya tiene el rol destino.
                var alreadyHasTarget = await dbContext.UserRoles.AnyAsync(
                    ur => ur.UserId == userId && ur.RoleId == targetRole.Id,
                    ct
                );

                if (!alreadyHasTarget)
                {
                    dbContext.UserRoles.Add(
                        new IdentityUserRole<Guid> { UserId = userId, RoleId = targetRole.Id }
                    );
                    convertedCount++;
                }
            }

            if (convertedCount > 0)
            {
                await dbContext.SaveChangesAsync(ct);
                logger.LogWarning(
                    "Rol legado {Legacy}: {Count} holder(s) convertido(s) a {Target}. "
                        + "Usuarios afectados: {UserIds}",
                    legacyName,
                    convertedCount,
                    targetName,
                    string.Join(", ", holderIds)
                );
            }

            // Eliminar el rol legado: cascade limpia UserRoles, RolePermissions,
            // ScopedRoleAssignments.
            dbContext.Roles.Remove(legacyRole);
            await dbContext.SaveChangesAsync(ct);
            logger.LogInformation(
                "Rol legado eliminado: {Legacy} (holders previamente transferidos a {Target})",
                legacyName,
                targetName
            );
        }
    }

    /// <summary>Permisos de telemedicina por perfil (declarados ANTES de DefaultRoles:
    /// los collection expressions con spread evalúan al inicializar el campo).</summary>
    private static readonly string[] AllTelemedicinePermissions =
    [
        PermissionCodes.TelemedicineRequestsCreate,
        PermissionCodes.TelemedicineRequestsView,
        PermissionCodes.TelemedicineRequestsConfirm,
        PermissionCodes.TelemedicineAppointmentsSchedule,
        PermissionCodes.TelemedicineAppointmentsView,
        PermissionCodes.TelemedicineAppointmentsCancel,
        PermissionCodes.TelemedicineAppointmentsReschedule,
        PermissionCodes.TelemedicineAgendaView,
        PermissionCodes.TelemedicineAlertsView,
        PermissionCodes.TelemedicineSessionsManage,
        PermissionCodes.TelemedicineAdminView,
    ];

    private static readonly string[] ProfessionalTelemedicinePermissions =
    [
        PermissionCodes.TelemedicineRequestsView,
        PermissionCodes.TelemedicineRequestsConfirm,
        PermissionCodes.TelemedicineAppointmentsSchedule,
        PermissionCodes.TelemedicineAppointmentsView,
        PermissionCodes.TelemedicineAppointmentsCancel,
        PermissionCodes.TelemedicineAppointmentsReschedule,
        PermissionCodes.TelemedicineAgendaView,
        PermissionCodes.TelemedicineAlertsView,
    ];

    private static readonly string[] StaffTelemedicinePermissions =
    [
        PermissionCodes.TelemedicineRequestsCreate,
        PermissionCodes.TelemedicineRequestsView,
        PermissionCodes.TelemedicineAppointmentsSchedule,
        PermissionCodes.TelemedicineAppointmentsView,
        PermissionCodes.TelemedicineAppointmentsCancel,
        PermissionCodes.TelemedicineAppointmentsReschedule,
        PermissionCodes.TelemedicineAgendaView,
    ];

    private static readonly string[] ViewerTelemedicinePermissions =
    [
        PermissionCodes.TelemedicineRequestsView,
        PermissionCodes.TelemedicineAppointmentsView,
        PermissionCodes.TelemedicineAgendaView,
    ];

    /// <summary>Rol → (descripción, códigos de permiso por defecto).</summary>
    private static readonly (
        string Role,
        string Description,
        string[] Permissions
    )[] DefaultRoles =
    [
        ("clinical_admin", "Administraci?n cl?nica de bienestar",
        [
            PermissionCodes.PatientsView, PermissionCodes.PatientsDelete, PermissionCodes.PatientsExport,
            PermissionCodes.WellnessView, PermissionCodes.WellnessManage,
            PermissionCodes.WellnessParametersPublish, PermissionCodes.ProgramProfile360View,
            "Program.Export",
        ]),
        ("coach", "Acompa?amiento y edici?n de planes en su alcance",
        [
            PermissionCodes.PatientsViewOwn, PermissionCodes.WellnessView, PermissionCodes.WellnessManage,
            PermissionCodes.ProgramProfile360View,
        ]),
        ("content_reviewer", "Revisi?n y aprobaci?n editorial de bienestar",
        [
            PermissionCodes.WellnessView, PermissionCodes.WellnessContentApprove,
        ]),
        (
            "NutritionReviewer",
            "Nutricionista revisor: valida y aprueba planes de las personas a su cargo",
            [PermissionCodes.WellnessView, PermissionCodes.WellnessManage,
             PermissionCodes.NutritionPlansApprove, PermissionCodes.NutritionManage, PermissionCodes.NutritionApprove,
               PermissionCodes.PatientsViewOwn,
             PermissionCodes.HealthTestsViewOwn]
        ),
        (
            "OrganizationAdmin",
            "Administra la organización: estructura, empleados y profesionales",
            [
                PermissionCodes.OrganizationsView,
                PermissionCodes.OrganizationsCreate,
                PermissionCodes.OrganizationsUpdate,
                PermissionCodes.OrganizationsDelete,
                PermissionCodes.ClinicsView,
                PermissionCodes.ClinicsCreate,
                PermissionCodes.ClinicsUpdate,
                PermissionCodes.ClinicsDelete,
                PermissionCodes.LocationsView,
                PermissionCodes.LocationsCreate,
                PermissionCodes.LocationsUpdate,
                PermissionCodes.LocationsDelete,
                PermissionCodes.EmployeesView,
                PermissionCodes.EmployeesCreate,
                PermissionCodes.EmployeesUpdate,
                PermissionCodes.EmployeesDelete,
                PermissionCodes.ProfessionalsView,
                PermissionCodes.ProfessionalsCreate,
                PermissionCodes.ProfessionalsUpdate,
                PermissionCodes.ProfessionalsDelete,
                PermissionCodes.PatientsView,
                PermissionCodes.PatientsCreate,
                PermissionCodes.PatientsUpdate,
                PermissionCodes.PatientsDelete,
                PermissionCodes.PatientsExport,
                PermissionCodes.PatientsBulkUpdate,
                PermissionCodes.DocumentsView,
                PermissionCodes.DocumentsUpload,
                PermissionCodes.DocumentsUpdate,
                PermissionCodes.DocumentsDelete,
                PermissionCodes.ClinicalRecordsView,
                PermissionCodes.ClinicalRecordsCreate,
                PermissionCodes.ClinicalRecordsUpdate,
                .. AllTelemedicinePermissions,
                .. ModuleAdminPermissions,
                .. PrescriberPermissions,
                PermissionCodes.CommunityView,
                PermissionCodes.CommunityModerate,
                PermissionCodes.CommunityManage,
                PermissionCodes.LegalDocumentsView,
                PermissionCodes.LegalDocumentsManage,
                PermissionCodes.WellnessView,
                PermissionCodes.WellnessManage,
            ]
        ),
        (
            "ClinicAdmin",
            "Administra una clínica y sus sedes",
            [
                PermissionCodes.ClinicsView,
                PermissionCodes.ClinicsUpdate,
                PermissionCodes.LocationsView,
                PermissionCodes.LocationsCreate,
                PermissionCodes.LocationsUpdate,
                PermissionCodes.EmployeesView,
                PermissionCodes.EmployeesCreate,
                PermissionCodes.EmployeesUpdate,
                PermissionCodes.ProfessionalsView,
                PermissionCodes.ProfessionalsCreate,
                PermissionCodes.ProfessionalsUpdate,
                PermissionCodes.PatientsView,
                PermissionCodes.PatientsCreate,
                PermissionCodes.PatientsUpdate,
                PermissionCodes.DocumentsView,
                PermissionCodes.DocumentsUpload,
                PermissionCodes.DocumentsUpdate,
                PermissionCodes.ClinicalRecordsView,
                PermissionCodes.ClinicalRecordsCreate,
                PermissionCodes.ClinicalRecordsUpdate,
                .. AllTelemedicinePermissions,
                .. ModuleAdminPermissions,
                .. PrescriberPermissions,
                PermissionCodes.CommunityModerate,
                PermissionCodes.CommunityManage,
                PermissionCodes.LegalDocumentsView,
                PermissionCodes.LegalDocumentsManage,
                PermissionCodes.WellnessView,
                PermissionCodes.WellnessManage,
            ]
        ),
        (
            "ClinicalDirector",
            "Dirección clínica: supervisa historiales y profesionales",
            [
                PermissionCodes.PatientsView,
                PermissionCodes.PatientsUpdate,
                PermissionCodes.DocumentsView,
                PermissionCodes.ClinicalRecordsView,
                PermissionCodes.ClinicalRecordsCreate,
                PermissionCodes.ClinicalRecordsUpdate,
                PermissionCodes.ProfessionalsView,
                PermissionCodes.EmployeesView,
                PermissionCodes.TelemedicineSessionsManage,
                PermissionCodes.SosAlertsManage,
                .. ProfessionalTelemedicinePermissions,
                .. ModuleAdminPermissions,
                .. MediaManagementPermissions,
                .. PrescriberPermissions,
                PermissionCodes.LegalDocumentsView,
                PermissionCodes.WellnessView,
                PermissionCodes.WellnessManage,
            ]
        ),
        (
            "Professional",
            "Profesional clínico: atiende personas, registra historia clínica y agenda citas (consolida los roles legado Physician/Nutritionist/Psychologist)",
            [
                PermissionCodes.PatientsViewOwn,
                PermissionCodes.PatientsCreate,
                PermissionCodes.PatientsUpdate,
                PermissionCodes.DocumentsView,
                PermissionCodes.DocumentsUpload,
                PermissionCodes.DocumentsUpdate,
                PermissionCodes.ClinicalRecordsView,
                PermissionCodes.ClinicalRecordsCreate,
                PermissionCodes.ClinicalRecordsUpdate,
                PermissionCodes.HealthTestsViewOwn,
                PermissionCodes.HealthTestsAssign,
                PermissionCodes.HealthTestsReview,
                PermissionCodes.SosAlertsManage,
                // Biblioteca de medios: el profesional consulta el catálogo de
                // podcasts (Media.View); la edición editorial es de dirección
                // clínica/Admin.
                PermissionCodes.MediaView,
                .. PrescriberPermissions,
                .. ProfessionalTelemedicinePermissions,
                PermissionCodes.LegalDocumentsView,
            ]
        ),
        (
            "Nurse",
            "Enfermería: soporte clínico y registro",
            [
                PermissionCodes.PatientsViewOwn,
                PermissionCodes.PatientsUpdate,
                PermissionCodes.DocumentsView,
                PermissionCodes.DocumentsUpload,
                PermissionCodes.DocumentsUpdate,
                PermissionCodes.ClinicalRecordsView,
                PermissionCodes.ClinicalRecordsCreate,
                PermissionCodes.ClinicalRecordsUpdate,
                PermissionCodes.PrescriptionsView,
                .. ViewerTelemedicinePermissions,
                PermissionCodes.LegalDocumentsView,
            ]
        ),
        (
            "Receptionist",
            "Recepción: agenda, registro de personas y documentos",
            [
                PermissionCodes.PatientsView,
                PermissionCodes.PatientsCreate,
                PermissionCodes.DocumentsView,
                PermissionCodes.DocumentsUpload,
                PermissionCodes.DocumentsUpdate,
                PermissionCodes.ProfessionalsView,
                PermissionCodes.PrescriptionsView,
                .. StaffTelemedicinePermissions,
                .. ModuleAdminPermissions,
                PermissionCodes.LegalDocumentsView,
            ]
        ),
        (
            "CareCoordinator",
            "Coordinación de cuidados: seguimiento de la persona",
            [
                PermissionCodes.PatientsView,
                PermissionCodes.DocumentsView,
                PermissionCodes.ClinicalRecordsView,
                PermissionCodes.ProfessionalsView,
                PermissionCodes.PrescriptionsView,
                .. ViewerTelemedicinePermissions,
                .. ModuleAdminPermissions,
                PermissionCodes.LegalDocumentsView,
                PermissionCodes.WellnessView,
            ]
        ),
        (
            "Finance",
            "Financiero: acceso a información financiera sin acceso clínico",
            [
                PermissionCodes.FinanceView,
                PermissionCodes.FinanceManage,
                PermissionCodes.EmployeesView,
                PermissionCodes.ProfessionalsView,
                PermissionCodes.LegalDocumentsView,
            ]
        ),
        (
            "Auditor",
            "Auditor: solo lectura de reportes, personas, documentos y auditoría",
            [
                PermissionCodes.ReportsView,
                PermissionCodes.PatientsView,
                PermissionCodes.DocumentsView,
                PermissionCodes.AuditView,
                PermissionCodes.EmployeesView,
                PermissionCodes.ProfessionalsView,
                PermissionCodes.TelemedicineAdminView,
                PermissionCodes.AppointmentsAdminView,
                PermissionCodes.LegalDocumentsView,
            ]
        ),
    ];
}
