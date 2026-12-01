# KAN-155 · Acceso a datos de salud en el ERP

La organización de la clínica del expediente es el tenant. El ERP resuelve `X-Organization-Id` y `X-Clinic-Id` en PostgreSQL y comprueba las asignaciones activas y los permisos efectivos en Auth. Si se envían ambos encabezados, la clínica debe pertenecer a la organización indicada. Un usuario de staff necesita una asignación local. `Admin` conserva el acceso de plataforma cuando no selecciona contexto. La app del paciente usa el JWT para acceder a su propio expediente.

## Matriz sembrada

`Admin` y `Auditor` son los roles existentes de Identity. Se asignan `coach`, `clinical_admin` y `Auditor` con el scope de organización o clínica correspondiente. El coach conserva la condición de tener una asignación profesional activa. La publicación y la firma requieren grants globales porque los parámetros y los borradores son compartidos.

| Rol | Ver persona | Editar plan | Publicar parámetros | Aprobar contenido | Exportar | Borrar |
| --- | --- | --- | --- | --- | --- | --- |
| `coach` | `Patients.ViewOwn`, `Wellness.View` | `Wellness.Manage` | — | — | — | — |
| `clinical_admin` | `Patients.View`, `Wellness.View` | `Wellness.Manage` | `Wellness.Parameters.Publish` global y MFA | — | `Patients.Export`, `Program.Export` | `Patients.Delete` |
| `content_reviewer` | — | — | — | `Wellness.Content.Approve` global | — | — |
| `Admin` | Permisos del catálogo por `AdminSeeder` | Sí | Global y MFA | Sujeto a las reglas de firma y revisión existentes | Sí | Sí |
| `Auditor` | `Patients.View`, `Audit.View` y permisos de lectura existentes | — | — | — | — | — |

Un rol `Auditor` activo hace que la cuenta ERP completa sea de solo lectura incluso si tiene otros roles o grants. La API devuelve 403 en métodos de mutación. Auth permite que el auditor cierre o renueve su propia sesión. PostgreSQL bloquea las mutaciones sobre las tablas con RLS y admite el registro de los accesos de lectura.

## MFA y sesiones

La opción de Auth `Auth:Mfa:EnforceAdministrative` tiene valor predeterminado `false`. En ese estado, las cuentas administrativas pueden iniciar sesión con contraseña y conservar la rotación de refresh existente. Pueden enviar `authenticatorCode` para obtener un JWT con `erp_mfa` tras validar el TOTP. La publicación de parámetros sigue exigiendo esa prueba.

Con `true` (variable de entorno `Auth__Mfa__EnforceAdministrative`), `Admin`, `clinical_admin`, `OrganizationAdmin` y `ClinicAdmin` requieren contraseña y TOTP para el login ERP, incluidas las asignaciones con scope. Los tokens administrativos sin `erp_mfa` dejan de ser válidos. Al vencer el access token de un administrador, se requiere otro login con TOTP. El ERP comprueba la vigencia del token en Auth en cada solicitud. Cerrar la sesión ERP cambia su versión y revoca los refresh tokens.

Para enrolar una cuenta, define `AUTH_ERP_MFA_USER_ID` con su UUID y `AUTH_ERP_MFA_KEY_FILE` con una ruta nueva en un directorio accesible solo al operador. Ejecuta el binario de Auth con `--enroll-erp-mfa`. Identity genera la clave TOTP e invalida el sello de seguridad. Transfiere la clave por el canal seguro de enrolamiento y retira el archivo privado. Antes de activar el flag, enrola las cuentas administrativas y asegura que el cliente ERP envíe `authenticatorCode` en `POST /api/auth/login` con `application: "erp"`.

## PostgreSQL y auditoría

La migración `20261130190000_EnableHealthTenantIsolation` fuerza RLS en `app.patient_profiles`, las tablas por persona de Motor 365 y las relaciones de mediciones, expedientes, documentos, nutrición, Health Tests y programa incluidas en la migración. Los hijos consultan su padre con RLS y `WITH CHECK` bloquea cambios que saquen la fila del ámbito autorizado. La vista de signos vitales hereda RLS de sus tablas base. Los parámetros y los borradores compartidos llevan el bloqueo de escritura para auditor.

Las conexiones HTTP usan un rol PostgreSQL sin `SUPERUSER` ni `BYPASSRLS`. La migración extiende los grants de `app_user` a las tablas de Motor y a la escritura de eventos de lectura. El propietario ejecuta DDL y migraciones. Los jobs internos trabajan con contexto de sistema. Las rutas internas de Telemedicina y las descargas firmadas activan su contexto después de comprobar la credencial existente. Los servicios que consultan expedientes directamente deben conservar su conexión de confianza con los grants correspondientes.

La API enlaza actor y tenant a cada conexión y Npgsql elimina el contexto al devolverla al pool. Los triggers registran actor, recurso, organización y clínica cuando corresponden. Los nuevos eventos omiten el contenido clínico. Los GET clínicos cubiertos y las exportaciones registran el acceso antes de enviar el resultado. En los listados se registra la colección consultada. El histórico sin tenant y las operaciones globales quedan en el ámbito de plataforma.

El despliegue coordina Auth, la migración y la API. La API utiliza los datos de asignación activa que publica Auth. El `Down` retira políticas, triggers, grants nuevos e índice, y conserva los eventos escritos.

## Verificación

`COP_TEST_DB_CONNECTION` debe apuntar a un PostgreSQL local efímero que permita crear bases y roles. `Kan155_HttpYPostgresAislanTenantsYAuditanAlActor` prueba HTTP con el controlador de pacientes, consultas SQL con un usuario sin bypass, escrituras, limpieza del pool y auditoría.
