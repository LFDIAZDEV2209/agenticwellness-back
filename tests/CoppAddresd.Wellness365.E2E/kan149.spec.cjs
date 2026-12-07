const { expect, test } = require('@playwright/test');
const { connectClients } = require('./client-fixtures.cjs');

const api = 'http://127.0.0.1:51490';
const erpOrigin = 'http://127.0.0.1:51491';
const appOrigin = 'http://127.0.0.1:51492';
const instant = '2026-01-15T18:00:00Z';
const paramsPath = '/v1/engine/params';
const historyPath = '/api/v1/erp/motor365/parameters/versions';
const draftsPath = '/api/v1/erp/motor365/parameters/drafts';
const headers = ({ accessToken }) => ({ Authorization: 'Bearer ' + accessToken });
const draftEditorName = 'Crear borrador de parámetros';
const floorLabel = 'Piso energético femenino';

async function routeParameterApi(browserContext) {
  for (const path of [paramsPath, historyPath, draftsPath]) {
    await browserContext.route('**' + path + '**', async route => {
      const url = new URL(route.request().url());
      await route.fulfill({ response: await route.fetch({ url: api + url.pathname + url.search }) });
    });
  }
}

async function checked(reply, status = 200) {
  expect(reply.status(), await reply.text()).toBe(status);
  return status === 200 ? reply.json() : undefined;
}

async function readAntaresDay(page, navigate) {
  const [response] = await Promise.all([
    page.waitForResponse(response => new URL(response.url()).pathname === '/api/v1/people/me/plan'),
    navigate(),
  ]);
  const day = await checked(response);
  await expect(page.getByRole('heading', { name: /¡Hola/ })).toBeVisible();
  expect(day.nutrition.kcal).toBeGreaterThan(0);
  return day;
}

test('un cambio de parámetros sin revisión no se publica ni llega al plan de Antares', async ({ browser, request }) => {
  await checked(await request.post('/fixture/reset', {
    data: { postgres: true, instant: '2026-01-01T18:00:00Z' },
  }), 204);
  await checked(await request.put('/fixture/clock', { data: { instant } }), 204);
  const session = client => request.get('/fixture/session/' + client).then(checked);
  const [app, erp] = await Promise.all([session('app'), session('erp-clinical-admin')]);
  const options = { headers: headers(erp) };
  const before = await checked(await request.get(paramsPath, options));
  // La base del fixture es desechable. Una ejecución ya fallida no es una base válida.
  expect(before.params_version, 'Usar una base PostgreSQL nueva para cada ejecución').toBe(1);

  const appContext = await browser.newContext({ locale: 'es-CO', viewport: { width: 390, height: 844 } });
  const erpContext = await browser.newContext({ locale: 'es-CO' });
  try {
    await connectClients(appContext, app, erpContext, erp, { api, erpOrigin, appOrigin, instant });
    await erpContext.route('**/api/auth/me', route => route.fulfill({ json: {
      id: erp.userId, email: 'qa@example.invalid', firstName: 'Admin', lastName: 'QA',
      roles: ['clinical_admin'], permissions: ['Wellness.Parameters.Publish'],
    } }));
    await routeParameterApi(erpContext);
    const [erpPage, appPage] = await Promise.all([erpContext.newPage(), appContext.newPage()]);
    await appPage.clock.setFixedTime(new Date(instant));
    const initialDay = await readAntaresDay(appPage, () => appPage.goto(appOrigin));
    expect(initialDay.params_version).toBe(before.params_version);

    const path = erpOrigin + '/settings/motor365-parameters';
    await erpPage.goto(path);
    const current = erpPage.getByRole('listitem').filter({
      has: erpPage.getByText('Vigente', { exact: true }),
    });
    await expect(current).toContainText('Versión 1');

    // Intentar la escritura legada comprueba que ni un editor autorizado puede omitir la revisión.
    const reason = 'KAN-149 · cambio sin firma';
    const attempt = await request.put(paramsPath, { ...options, data: {
      params: { floorF: 2500 }, expectedVersion: before.params_version, reason,
    } });
    expect([200, 202, 204, 403, 409, 422], await attempt.text()).toContain(attempt.status());

    const [after, nextDay] = await Promise.all([
      request.get(paramsPath, options).then(checked),
      readAntaresDay(appPage, () => appPage.reload()),
      erpPage.reload(),
    ]);
    await expect(erpPage.getByRole('heading', { name: 'Versiones publicadas' })).toBeVisible();
    await test.info().attach('resultado-publicacion', {
      contentType: 'application/json',
      body: JSON.stringify({
        writeStatus: attempt.status(),
        activeVersion: { before: before.params_version, after: after.params_version },
        antaresVersion: { before: initialDay.params_version, after: nextDay.params_version },
        antaresKcal: { before: initialDay.nutrition.kcal, after: nextDay.nutrition.kcal },
      }, null, 2),
    });
    await expect.soft(current, 'El ERP debe mantener vigente la revisión anterior').toContainText('Versión 1');
    await expect.soft(erpPage.getByRole('listitem').filter({ hasText: reason }),
      'El intento sin firma no debe figurar como publicación').toHaveCount(0);
    expect.soft(attempt.status(), 'La ruta legada debe rechazar el guardado directo').toBe(409);
    expect.soft(after.params_version, 'La API no debe activar una revisión sin firma').toBe(before.params_version);
    expect.soft(nextDay.params_version, 'Antares no debe consumir la revisión sin firma').toBe(initialDay.params_version);
    expect.soft(nextDay.nutrition, 'Los objetivos de nutrición deben permanecer iguales').toEqual(initialDay.nutrition);
  } finally {
    await Promise.all([erpContext.unrouteAll({ behavior: 'ignoreErrors' }), appContext.unrouteAll({ behavior: 'ignoreErrors' })]);
    await Promise.all([erpContext.close(), appContext.close()]);
  }
});

test('un borrador del ERP requiere firma; Antares recalcula, revierte y avisa al vencer', async ({ browser, request }) => {
  await checked(await request.post('/fixture/reset', {
    data: { postgres: true, instant: '2026-01-01T18:00:00Z' },
  }), 204);
  await checked(await request.put('/fixture/clock', { data: { instant } }), 204);
  const session = client => request.get('/fixture/session/' + client).then(checked);
  const [app, publisher, reviewer, ineligible] = await Promise.all(
    ['app', 'erp-clinical-admin-assigned', 'erp-content-reviewer', 'erp-content-reviewer-ineligible'].map(session));
  const appHeaders = headers(app);
  const closure = { adh: 0.9, sleep: 7, energy: 4, pain: 0, sym: [], w: 79, waist: 85, ex: true };
  const weeks = [1, 2, 3, 8, 9, 10];
  await checked(await request.put('/v1/people/' + app.patientId, { headers: appHeaders, data: {
    log: Object.fromEntries(weeks.map(day => [day, { ...closure, waist: null, ex: 1 }])),
  } }));
  const closeDay = (day, data = closure) => request.put('/api/v1/people/me/logs/' + day, {
    headers: appHeaders, data,
  }).then(reply => checked(reply, 204));
  await closeDay(14);
  const readSync = async () => {
    const plan = await checked(await request.get('/api/v1/people/me/plan?includeSync=true', { headers: appHeaders }));
    return plan.sync;
  };
  const readRecordedLogs = () => readSync().then(sync => sync.logs);
  const recordedLogs = await readRecordedLogs();
  expect(recordedLogs.map(log => log.day)).toEqual([...weeks, 14]);
  expect(recordedLogs.at(-1)).toEqual({
    day: 14, date: '2026-01-14', adherence: 0.9, weightKg: 79, waistCm: 85, completedExercise: true,
  });
  const readWeek = () => request.get('/api/v1/people/me/weekly-events', { headers: appHeaders }).then(checked);
  const persistedWeeks = () => request.get('/fixture/weekly-events').then(checked).then(rows => rows.sort(
    (left, right) => left.d - right.d || left.planVersion - right.planVersion || left.paramsVersion - right.paramsVersion));
  const recordedWeek = await readWeek();
  expect(recordedWeek).toEqual([expect.objectContaining({ d: 14, k: 'ajuste', delta: -100, params_version: 1 })]);
  const weeklyRows = await persistedWeeks();
  const expectHistoryUnchanged = async () => {
    const sync = await readSync();
    expect(sync.events.filter(event => ['sin', 'ajuste'].includes(event.k))).toEqual(recordedWeek);
    expect(await readWeek()).toEqual(recordedWeek);
    expect(await persistedWeeks()).toEqual(weeklyRows);
  };
  await expectHistoryUnchanged();
  const before = await checked(await request.get(paramsPath, { headers: headers(publisher) }));
  const validUntil = '2026-01-16T00:00:00Z';
  const reason = 'Candidato AWA-141';
  const floorF = before.params.floorF === 2500 ? 2400 : 2500;
  const expectedDraft = { params: { floorF }, reason, expectedVersion: before.params_version };
  const erpContext = await browser.newContext({ locale: 'es-CO', timezoneId: 'UTC' });
  const reviewerContext = await browser.newContext({ locale: 'es-CO', timezoneId: 'UTC' });
  const context = await browser.newContext({ locale: 'es-CO', viewport: { width: 390, height: 844 } });
  try {
    await connectClients(context, app, erpContext, publisher, { api, appOrigin, erpOrigin, instant });
    await connectClients(reviewerContext, reviewer, null, null, { api, appOrigin: erpOrigin, instant });
    async function openReview(browserContext, auth, role, permission) {
      await browserContext.route('**/api/auth/me', route => route.fulfill({ json: {
        id: auth.userId, email: 'qa@example.invalid', firstName: 'Persona', lastName: 'QA',
        roles: [role], permissions: role === 'clinical_admin'
          ? [permission, 'Program.Profile360View'] : [permission],
      } }));
      if (role === 'clinical_admin') {
        await browserContext.route('**/api/v1/patients?**', route => route.fulfill({ json: {
          data: [{ id: app.patientId, firstName: 'Paciente', lastName: 'Ensayo', medicalRecordNumber: null }],
          total: 1, page: 1, pageSize: 5, totalPages: 1,
        } }));
      }
      await routeParameterApi(browserContext);
      const page = await browserContext.newPage();
      await page.goto(erpOrigin + '/settings/motor365-parameters');
      const review = page.getByRole('region', { name: 'Revisión profesional de parámetros' });
      await expect(review).toBeVisible();
      return { page, review };
    }

    const { page: erpPage, review } = await openReview(
      erpContext, publisher, 'clinical_admin', 'Wellness.Parameters.Publish');
    const editor = erpPage.getByRole('region', { name: draftEditorName, exact: true });
    const floor = editor.getByLabel(floorLabel, { exact: true });
    await expect(floor).toHaveValue(String(before.params.floorF));
    await floor.fill(String(floorF));
    await editor.getByLabel('Motivo del cambio').fill(reason, { timeout: 10000 });
    const [stageResponse] = await Promise.all([
      erpPage.waitForResponse(response => new URL(response.url()).pathname === draftsPath
        && response.request().method() === 'POST'),
      editor.getByRole('button', { name: 'Guardar borrador', exact: true }).click(),
    ]);
    expect(stageResponse.request().postDataJSON()).toEqual(expectedDraft);
    const draft = await checked(stageResponse);
    expect(draft).toMatchObject({
      area: 'nutrition', status: 'pending', baseVersion: before.params_version, parameters: { floorF },
    });
    expect(draft.hash).toMatch(/^[a-f0-9]{64}$/);
    const draftPath = draftsPath + '/' + draft.id;
    await checked(await request.post(draftPath + '/publish', { headers: headers(publisher) }), 409);
    expect(await checked(await request.get(paramsPath, { headers: headers(publisher) }))).toEqual(before);

    const draftButton = panel => panel.getByRole('button').filter({ hasText: reason });
    await draftButton(review).click();
    await expect(review.getByRole('button', { name: 'Publicar revisión' })).toBeDisabled();
    const approval = { hash: draft.hash, validUntil, notes: 'Firma sintética QA' };
    await checked(await request.post(draftPath + '/approve', { headers: headers(publisher), data: approval }), 403);
    await checked(await request.post(draftPath + '/approve', { headers: headers(ineligible), data: approval }), 403);
    await checked(await request.post(draftPath + '/approve', { headers: headers(reviewer), data: {
      ...approval, hash: '0'.repeat(64),
    } }), 409);
    const signer = await openReview(
      reviewerContext, reviewer, 'content_reviewer', 'Wellness.Content.Approve');
    await draftButton(signer.review).click();
    await expect(signer.page.getByRole('region', { name: draftEditorName, exact: true })).toHaveCount(0);
    await checked(await request.post(draftsPath, { headers: headers(reviewer), data: expectedDraft }), 403);
    await expect(signer.review.getByRole('table', { name: 'Diferencias de parámetros' })).toBeVisible();
    await signer.review.getByLabel('Válido hasta').fill(validUntil.slice(0, 16));
    await signer.review.getByLabel('Notas de revisión').fill(approval.notes);
    const [approvalResponse] = await Promise.all([
      signer.page.waitForResponse(response => new URL(response.url()).pathname === draftPath + '/approve'),
      signer.review.getByRole('button', { name: 'Aprobar revisión' }).click(),
    ]);
    const approved = await checked(approvalResponse);
    expect(approved).toMatchObject({
      status: 'approved', approval: { reviewerId: reviewer.userId, licenseNumber: 'QA-NUT-149' },
    });
    expect(Date.parse(approved.approval.approvedAt)).toBe(Date.parse(instant));
    expect(Date.parse(approved.approval.validUntil)).toBe(Date.parse(validUntil));
    await checked(await request.post(draftPath + '/publish', { headers: headers(reviewer) }), 403);
    await erpPage.reload();
    await draftButton(review).click();
    await expect(review.getByText('QA-NUT-149', { exact: true })).toBeVisible();
    const [publicationResponse] = await Promise.all([
      erpPage.waitForResponse(response => new URL(response.url()).pathname === draftPath + '/publish'),
      review.getByRole('button', { name: 'Publicar revisión' }).click(),
    ]);
    const published = await checked(publicationResponse);
    expect(published.publishedVersion).toBe(before.params_version + 1);
    expect(await checked(await request.post(draftPath + '/publish', { headers: headers(publisher) }))).toEqual(published);

    const page = await context.newPage();
    await page.clock.setFixedTime(new Date(instant));
    const day = await readAntaresDay(page, () => page.goto(appOrigin));
    expect(day.params_version).toBe(published.publishedVersion);
    expect(day.requiresLiveContentReview).toBe(true);
    expect(day).not.toHaveProperty('approval');
    expect(day.nutrition.kcal).toBe(draft.parameters.floorF);
    expect(await readRecordedLogs()).toEqual(recordedLogs);

    await expectHistoryUnchanged();
    const changedFloor = draft.parameters.floorF === 2500 ? 2400 : 2500;
    const next = await checked(await request.post(draftsPath, { headers: headers(publisher), data: {
      params: { floorF: changedFloor, step: 40 }, reason: 'Revisión KAN-149 que se revocará', expectedVersion: published.publishedVersion,
    } }));
    const nextPath = draftsPath + '/' + next.id;
    const impactPath = '/api/v1/people/' + app.patientId + '/plan/parameter-impact/' + next.id;
    await erpPage.reload();
    await review.getByRole('button').filter({ hasText: next.reason }).click();
    const preview = review.getByRole('region', { name: 'Impacto estimado antes de publicar', exact: true });
    await preview.getByLabel('Buscar persona con plan activo').fill('Ensayo');
    await preview.getByRole('button', { name: 'Paciente Ensayo' }).click();
    const [impactResponse] = await Promise.all([
      erpPage.waitForResponse(response => new URL(response.url()).pathname === impactPath),
      preview.getByRole('button', { name: 'Estimar impacto', exact: true }).click(),
    ]);
    const impact = await checked(impactResponse);
    await expect(preview.getByText(/días cambian/)).toBeVisible();
    expect(impact).toMatchObject({
      draftId: next.id, draftHash: next.hash, currentVersion: published.publishedVersion, appliesDraft: true,
    });
    expect(impact.days[0]).toMatchObject({
      day: day.day, before: { nutrition: { kcal: day.nutrition.kcal } }, after: { nutrition: { kcal: changedFloor } },
    });
    expect(await persistedWeeks()).toEqual(weeklyRows);
    await expectHistoryUnchanged();
    await checked(await request.post(nextPath + '/approve', { headers: headers(reviewer), data: {
      ...approval, hash: next.hash,
    } }));
    const replacement = await checked(await request.post(nextPath + '/publish', { headers: headers(publisher) }));
    const changedDay = await readAntaresDay(page, () => page.reload());
    expect(replacement.publishedVersion).toBe(published.publishedVersion + 1);
    expect(changedDay.params_version).toBe(replacement.publishedVersion);
    expect(changedDay.nutrition.kcal).toBe(changedFloor);
    expect(changedDay.nutrition.kcal).not.toBe(day.nutrition.kcal);
    expect(await readRecordedLogs()).toEqual(recordedLogs);
    await expectHistoryUnchanged();
    // Un cambio solo de ejercicio no debe recalcular la semana con el nuevo paso energético.
    await closeDay(14, { ...closure, ex: false });
    await expectHistoryUnchanged();
    await closeDay(14);
    expect(await readRecordedLogs()).toEqual(recordedLogs);
    await expectHistoryUnchanged();
    const readRevision = version => request.get(historyPath + '/' + version, { headers: headers(publisher) }).then(checked);
    const historyBefore = await Promise.all([published.publishedVersion, replacement.publishedVersion].map(readRevision));
    const revoked = await checked(await request.post(nextPath + '/revoke', { headers: headers(reviewer), data: {
      reason: 'Retiro sintético QA',
    } }));
    expect(revoked).toMatchObject({
      status: 'revoked', revocation: { revokedBy: reviewer.userId, reason: 'Retiro sintético QA' },
    });
    await checked(await request.post(nextPath + '/publish', { headers: headers(publisher) }), 409);
    const restoredDay = await readAntaresDay(page, () => page.reload());
    expect(restoredDay.params_version).toBe(published.publishedVersion);
    expect(restoredDay.nutrition).toEqual(day.nutrition);
    expect(await readRecordedLogs()).toEqual(recordedLogs);
    expect(await checked(await request.get(historyPath, { headers: headers(publisher) })))
      .toMatchObject({ currentVersion: published.publishedVersion });
    expect(await Promise.all([published.publishedVersion, replacement.publishedVersion].map(readRevision)))
      .toEqual(historyBefore);
    await expectHistoryUnchanged();

    // Cerrar otro día no vuelve a registrar la decisión anterior.
    await closeDay(15);
    await expectHistoryUnchanged();

    // Una corrección al cierre de esa semana sí deja una nueva decisión, sin borrar la original.
    await closeDay(14, { ...closure, sym: ['hambre'] });
    const correctedWeek = await readWeek();
    expect(correctedWeek).toEqual([
      expect.objectContaining({ d: 14, k: 'sin', delta: 0, params_version: published.publishedVersion }),
    ]);
    expect((await readSync()).events.filter(event => ['sin', 'ajuste'].includes(event.k))).toEqual(correctedWeek);
    expect(await persistedWeeks()).toEqual([
      ...weeklyRows, expect.objectContaining({ d: 14, k: 'sin', delta: 0, paramsVersion: published.publishedVersion }),
    ]);

    // La versión activa queda en la revisión previa; un borrador se basa en la última publicación.
    await erpPage.reload();
    await expect(floor).toHaveValue(String(changedFloor));

    await checked(await request.put('/fixture/clock', { data: { instant: validUntil } }), 204);
    const [response] = await Promise.all([
      page.waitForResponse(response => new URL(response.url()).pathname === '/api/v1/people/me/plan'),
      page.reload(),
    ]);
    await checked(response, 409);
    expect(await response.json()).toMatchObject({ status: { code: 'content_review_unavailable' } });
    await expect(page.getByLabel('Tu Plan de Bienestar', { exact: true })
      .getByText('Parte de tu plan está pendiente de revisión profesional.', { exact: true })).toBeVisible();
    expect(await checked(await request.get(draftPath, { headers: headers(publisher) })))
      .toMatchObject({ status: 'expired', publishedVersion: published.publishedVersion });
    await erpPage.reload();
    await expect(erpPage.getByText('No hay una revisión vigente para nutrición.', { exact: true })).toBeVisible();

    // Definición tiene una aprobación previa y no depende del nuevo paquete nutricional.
    await checked(await request.post('/fixture/reset', { data: { postgres: true, instant: validUntil, goal: 2 } }), 204);
    expect((await readAntaresDay(page, () => page.reload())).params_version).toBe(1);

    // Una nueva firma puede renovar el mismo contenido. No se cambia un valor clínico solo para firmar de nuevo.
    const renewal = await checked(await request.post(draftsPath, { headers: headers(publisher), data: {
      params: {}, reason: 'Renovación de la aprobación', expectedVersion: published.publishedVersion + 1,
    } }));
    expect(renewal).toMatchObject({ hash: next.hash, status: 'pending' });
    const renewalPath = draftsPath + '/' + renewal.id;
    await checked(await request.post(renewalPath + '/approve', { headers: headers(reviewer), data: {
      hash: renewal.hash, validUntil: '2026-01-17T00:00:00Z',
    } }));
    const renewed = await checked(await request.post(renewalPath + '/publish', { headers: headers(publisher) }));
    await checked(await request.post('/fixture/reset', { data: { postgres: true, instant: validUntil } }), 204);
    expect((await readAntaresDay(page, () => page.reload())).params_version).toBe(renewed.publishedVersion);
  } finally {
    const contexts = [context, erpContext, reviewerContext];
    await Promise.all(contexts.map(c => c.unrouteAll({ behavior: 'ignoreErrors' })));
    await Promise.all(contexts.map(c => c.close()));
  }
});
