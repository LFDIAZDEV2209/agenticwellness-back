using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CoppAddresd.Infrastructure.Migrations;

/// <summary>Admite transiciones de pausa de ejercicio sin alterar el historial existente.</summary>
[DbContext(typeof(AppDbContext))]
[Migration("20261130182000_AddMotor365ExercisePauseEvents")]
public sealed class AddMotor365ExercisePauseEvents : Migration
{
    private const string Constraint = "ck_motor365_engine_event_kind";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(Constraint, "engine_event", "app");
        migrationBuilder.AddCheckConstraint(Constraint, "engine_event",
            "kind IN ('meta', 'modo', 'sin', 'ajuste', 'pausa_ej', 'reanudar_ej')", "app");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // El motor de BD rechazará el rollback si ya existen transiciones. No eliminar historial.
        migrationBuilder.DropCheckConstraint(Constraint, "engine_event", "app");
        migrationBuilder.AddCheckConstraint(Constraint, "engine_event",
            "kind IN ('meta', 'modo', 'sin', 'ajuste')", "app");
    }
}
