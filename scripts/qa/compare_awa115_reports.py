"""Compara los agregados de dos inventarios AWA-115 sin conectarse a PostgreSQL."""

import argparse
import json
from pathlib import Path


GROUPS = {"identity", "legacy", "canonical", "active_83w_goal_coverage", "active_83w_replan_checkpoint"}
UNBROKEN_LINKS = {
    "identity.broken_account_links", "identity.shared_account_links", "canonical.consent_owner_mismatches",
    "legacy.enrollments.broken_profile_links", "legacy.enrollments.broken_template_links",
    "legacy.xp.broken_enrollment_links", "legacy.streak.broken_enrollment_links",
}
REQUIRED_COUNTERS = {
    "identity.all_profiles", "identity.active_profiles", "identity.active_profiles_with_document",
    "legacy.enrollments.active_83_weeks", "legacy.xp.total", "legacy.xp.total_amount",
    "legacy.xp.total_patient_legacy_balance", "legacy.streak.total", "legacy.streak.total_current",
    "legacy.streak.total_longest", "canonical.protocol_rewards.total", "canonical.protocol_rewards.total_amount",
} | UNBROKEN_LINKS
FROZEN = {"identity.all_profiles", "identity.active_profiles", "identity.active_profiles_with_document"}


def counters(report):
    if not isinstance(report, dict) or type(report.get("report_version")) is not int or report["report_version"] != 1:
        raise ValueError("versión de informe incompatible")
    if set(report) - {"report_version"} != GROUPS:
        raise ValueError("secciones de informe incompatibles")

    def flatten(node, prefix):
        if not isinstance(node, dict) or not node:
            raise ValueError("forma de informe incompatible")
        for key, value in node.items():
            path = f"{prefix}.{key}" if prefix else key
            if not key or not key.isascii() or not all(c.islower() or c.isdigit() or c == "_" for c in key):
                raise ValueError("nombre de contador incompatible")
            if isinstance(value, dict):
                yield from flatten(value, path)
            elif type(value) in (int, bool):
                yield path, value
            else:
                raise ValueError("solo se aceptan contadores o indicadores agregados")

    values = dict(flatten({key: report[key] for key in GROUPS}, ""))
    if any(type(values.get(key)) is not int for key in REQUIRED_COUNTERS):
        raise ValueError("faltan contadores de protección")
    if type(values.get("identity.auth_normalized_email_unique_index_ready")) is not bool:
        raise ValueError("falta el indicador del índice de Auth")
    active_83 = values["legacy.enrollments.active_83_weeks"]
    for group in ("active_83w_goal_coverage.", "active_83w_replan_checkpoint."):
        if sum(value for key, value in values.items() if key.startswith(group)) != active_83:
            raise ValueError("los subtotales de la cohorte activa de 83 semanas no cuadran")
    return values


def compare(baseline, observed, mode):
    if mode not in {"additive", "rollback"}:
        raise ValueError("modo de comparación incompatible")
    before, after = counters(baseline), counters(observed)
    if before.keys() != after.keys() or any(type(before[k]) is not type(after[k]) for k in before):
        raise ValueError("los informes deben contener los mismos contadores y tipos")
    changes = {key: {"before": before[key], "after": after[key]} for key in sorted(before) if before[key] != after[key]}
    frozen_changes = [key for key in changes if key in FROZEN or key.startswith(("legacy.", "canonical.protocol_rewards."))]
    failures = set(changes if mode == "rollback" else frozen_changes)
    if mode == "additive":
        for key in UNBROKEN_LINKS:
            if after[key] != 0:
                failures.add(key)
        if not after["identity.auth_normalized_email_unique_index_ready"]:
            failures.add("identity.auth_normalized_email_unique_index_ready")
    return {"mode": mode, "aggregate_checks_passed": not failures, "failures": sorted(failures), "changes": changes}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("additive", "rollback"), required=True)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("observed", type=Path)
    args = parser.parse_args()
    try:
        result = compare(*(json.loads(path.read_text(encoding="utf-8-sig")) for path in (args.baseline, args.observed)), args.mode)
    except (OSError, ValueError):
        # No incluir rutas ni contenido del archivo en errores operativos.
        parser.exit(2, "No se pudieron comparar los informes: compruebe formato, versión y cobertura de cohorte.\n")
    print(json.dumps(result, sort_keys=True))
    return 0 if result["aggregate_checks_passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
