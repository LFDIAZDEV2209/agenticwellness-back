const { expect, test } = require('@playwright/test');
const { connectClients } = require('./client-fixtures.cjs');
const api = 'http://127.0.0.1:51490';
const erpOrigin = 'http://127.0.0.1:51491';
const appOrigin = 'http://127.0.0.1:51492';
const contentPath = '/api/v1/erp/motor365/content';
const draftPath = '/api/v1/erp/motor365/parameters/drafts';
const noticePath = '/api/v1/wellness/motor365/notices';
const planPath = '/api/v1/people/me/plan?includeMenu=true';
const instant = '2026-01-15T18:00:00Z';
const foodId = 'qa149-food';
const exerciseId = 'qa149-exercise';
const notices = { es: 'Aviso nutricional de prueba KAN-149.', en: 'KAN-149 test nutrition notice.' };
const exerciseLabel = { es: 'Movimiento de prueba KAN-149', en: 'KAN-149 test movement' };
const auth = session => ({ headers: { Authorization: 'Bearer ' + session.accessToken } });
const menuItems = day => day.mealPlan.meals.flatMap(meal => meal.options.flatMap(option => option.items));

async function checked(reply, status = 200) {
  expect(reply.status(), await reply.text()).toBe(status);
  return status === 200 ? reply.json() : undefined;
}

test('los catálogos y el aviso pasan de borrador a Antares con firmas independientes', async ({ browser, request }) => {
  await checked(await request.post('/fixture/reset', { data: { postgres: true, instant } }), 204);
  const [publisher, nutrition, exercise, legal, app, reader, ineligible] = await Promise.all(
    ['erp-clinical-admin', 'erp-content-reviewer', 'erp-exercise-reviewer', 'erp-legal-reviewer', 'app', 'erp', 'erp-content-reviewer-ineligible']
      .map(name => request.get('/fixture/session/' + name).then(checked)));
  const loadDay = () => request.get(planPath, auth(app)).then(checked);
  const before = await loadDay();
  const referenceFood = menuItems(before)[0].food;
  const foodCatalog = await request.get(contentPath + '/food-catalog/current', auth(publisher)).then(checked);
  const exerciseCatalog = await request.get(contentPath + '/exercise-catalog/current', auth(publisher)).then(checked);
  const referenceExercise = before.exercise.items[0].id;
  const { definition, guide } = exerciseCatalog.content.exercises[referenceExercise];
  const stage = (kind, reason, payload) => request.post(contentPath + '/' + kind + '/drafts', {
    ...auth(publisher), data: { expectedVersion: 1, reason, payload },
  }).then(checked);
  await checked(await request.post(contentPath + '/food-catalog/drafts', {
    ...auth(publisher), data: { expectedVersion: 1, reason: 'Retirar una referencia', payload: { remove: [referenceFood] } },
  }), 422);
  const food = await stage('food-catalog', 'Alimento KAN-149', { foods: {
    [foodId]: { ...foodCatalog.content.foods[referenceFood], es: 'Alimento de prueba KAN-149', en: 'KAN-149 test food' },
  }, alternatives: { [referenceFood]: [foodId] } });
  const movement = await stage('exercise-catalog', 'Ejercicio KAN-149', { exercises: {
    [exerciseId]: {
      definition: { ...definition, id: exerciseId, n: exerciseLabel.es },
      guide: { es: { ...guide.es, n: exerciseLabel.es }, en: { ...guide.en, n: exerciseLabel.en } },
      description: exerciseLabel, slotOf: referenceExercise,
    },
  } });
  await checked(await request.get(draftPath, auth(app)), 403);
  await checked(await request.get(draftPath, auth(reader)), 403);
  for (const [user, canApproveFood, canApproveMovement] of [
    [nutrition, true, false], [exercise, false, true], [legal, false, false],
    [publisher, false, false], [ineligible, false, false],
  ]) {
    const rows = await request.get(draftPath, auth(user)).then(checked);
    expect(rows.find(row => row.id === food.id)?.mayApprove).toBe(canApproveFood);
    expect(rows.find(row => row.id === movement.id)?.mayApprove).toBe(canApproveMovement);
    const detail = await request.get(draftPath + '/' + movement.id, auth(user)).then(checked);
    expect(detail.mayApprove).toBe(canApproveMovement);
  }
  const actions = (draft, action, session, data) => request.post(draftPath + '/' + draft.id + '/' + action, {
    ...auth(session), ...(data ? { data } : {}),
  });
  await checked(await actions(food, 'publish', publisher), 409);
  expect(menuItems(await loadDay()).some(item => item.food === foodId)).toBe(false);
  expect((await loadDay()).exercise.items.some(item => item.id === exerciseId)).toBe(false);
  expect(await request.get(noticePath, auth(app)).then(checked)).toMatchObject({ state: 'baseline' });
  for (const [draft, signer] of [[food, nutrition], [movement, exercise]]) {
    const signature = { hash: draft.hash, validUntil: '2026-01-17T00:00:00Z' };
    await checked(await actions(draft, 'approve', signer === nutrition ? legal : nutrition, signature), 403);
    expect(await checked(await actions(draft, 'approve', signer, signature))).toMatchObject({ status: 'approved' });
  }

  const appContext = await browser.newContext({ locale: 'es-CO', viewport: { width: 390, height: 844 } });
  const erpContext = await browser.newContext({ locale: 'es-CO' });
  const readerContext = await browser.newContext({ locale: 'es-CO' });
  try {
    await connectClients(appContext, app, erpContext, publisher, { api, erpOrigin, appOrigin, instant });
    await erpContext.route('**/api/auth/me', route => route.fulfill({ json: {
      id: publisher.userId, email: 'qa@example.invalid', firstName: 'QA', lastName: 'ERP', roles: ['clinical_admin'], permissions: [],
    } }));
    for (const [context, path] of [[appContext, noticePath], [erpContext, '/api/v1/erp/motor365/']]) {
      await context.route('**' + path + '**', async route => {
        const url = new URL(route.request().url());
        await route.fulfill({ response: await route.fetch({ url: api + url.pathname + url.search }) });
      });
    }
    const erp = await erpContext.newPage();
    await erp.goto(erpOrigin + '/settings/motor365-parameters');
    const review = erp.getByRole('region', { name: 'Revisión profesional de parámetros' });
    await review.getByRole('button', { name: 'Crear borrador de contenido' }).click();
    await review.getByLabel('Tipo de contenido').selectOption('legal-notices');
    await review.getByLabel('Motivo del borrador').fill('Aviso KAN-149');
    await review.getByLabel('Aviso en español').fill(notices.es);
    await review.getByLabel('Aviso en inglés').fill(notices.en);
    const [draftReply] = await Promise.all([
      erp.waitForResponse(response => response.url().endsWith('/legal-notices/drafts')),
      review.getByRole('button', { name: 'Guardar borrador' }).click(),
    ]);
    const notice = await checked(draftReply);
    const legalExpiry = '2026-01-16T00:00:00Z';
    await expect(review.getByRole('button', { name: 'Publicar revisión' })).toBeDisabled();
    const readNoticeDraft = user => request.get(draftPath + '/' + notice.id, auth(user)).then(checked);
    expect((await readNoticeDraft(nutrition)).mayApprove).toBe(false);
    expect((await readNoticeDraft(legal)).mayApprove).toBe(true);
    await checked(await actions(notice, 'approve', nutrition, { hash: notice.hash, validUntil: legalExpiry }), 403);
    await checked(await actions(notice, 'approve', legal, { hash: notice.hash, validUntil: legalExpiry }));
    expect((await readNoticeDraft(legal)).mayApprove).toBe(false);
    await erp.reload();
    for (const reason of ['Alimento KAN-149', 'Ejercicio KAN-149', 'Aviso KAN-149']) {
      await review.getByText(reason, { exact: true }).click();
      const [reply] = await Promise.all([
        erp.waitForResponse(response => response.url().includes(draftPath) && response.url().endsWith('/publish')),
        review.getByRole('button', { name: 'Publicar revisión' }).click(),
      ]);
      expect(await checked(reply)).toMatchObject({ publishedVersion: 2 });
    }

    const page = await appContext.newPage();
    await page.clock.setFixedTime(new Date(instant));
    await page.goto(appOrigin);
    await expect(page.getByText('Plan activo', { exact: true })).toBeVisible();
    const shortcut = page.locator('ion-button[aria-label="Nutrición"]').locator('button');
    await expect(shortcut).toBeVisible();
    await shortcut.press('Enter');
    await expect(page.getByRole('heading', { name: 'Dieta de hoy' })).toBeVisible();
    await expect(page.getByRole('note').filter({ hasText: notices.es })).toBeVisible();
    await expect(page.getByText('Alimento de prueba KAN-149', { exact: true }).first()).toBeVisible();
    const after = await loadDay();
    expect(after.contentVersions).toMatchObject({ 'food-catalog': 2, 'exercise-catalog': 2 });
    expect(menuItems(after)).toContainEqual(expect.objectContaining({ food: foodId }));
    expect(after.exercise.items).toContainEqual(expect.objectContaining({ id: exerciseId, description: exerciseLabel }));
    expect(await request.get('/v1/catalog/foods', auth(app)).then(checked)).toHaveProperty(foodId);
    expect(await request.get('/v1/catalog/exercises', auth(app)).then(checked)).toContainEqual(expect.objectContaining({ id: exerciseId }));

    await checked(await actions(food, 'revoke', nutrition, { reason: 'QA retiro independiente' }));
    const afterRevoke = await loadDay();
    expect(afterRevoke.mealPlan).toBeFalsy();
    expect(afterRevoke.unavailableContent).toContain('food-catalog');
    expect(afterRevoke.exercise.items).toContainEqual(expect.objectContaining({ id: exerciseId }));
    await checked(await request.get('/v1/catalog/foods', auth(app)), 409);
    await page.evaluate(() => window.dispatchEvent(new Event('focus')));
    await expect(page.getByText('Parte de tu plan está pendiente de revisión profesional.', { exact: true })).toBeVisible();
    await expect(page.getByText('Alimento de prueba KAN-149', { exact: true })).toHaveCount(0);
    await expect(page.getByRole('note').filter({ hasText: notices.es })).toBeVisible();

    await checked(await request.put('/fixture/clock', { data: { instant: legalExpiry } }), 204);
    expect(await request.get(noticePath, auth(app)).then(checked)).toMatchObject({ state: 'unavailable', notices: null });
    await page.evaluate(() => window.dispatchEvent(new Event('focus')));
    await expect(page.getByRole('note').filter({ hasText: 'Aviso de bienestar pendiente de revisión.' })).toBeVisible();
    expect((await loadDay()).exercise.items).toContainEqual(expect.objectContaining({ id: exerciseId }));

    await connectClients(readerContext, reader, null, null, { api, appOrigin: erpOrigin, instant });
    const profile = await readerContext.newPage();
    await profile.goto(erpOrigin + '/patients/' + app.patientId + '/360');
    const menu = profile.getByRole('region', { name: 'Menú de hoy' });
    await expect(menu.getByText('Pendiente de revisión profesional', { exact: true })).toBeVisible();
    await expect(profile.getByRole('region', { name: 'Ejercicio de hoy' }).getByText(exerciseLabel.es, { exact: true })).toBeVisible();
  } finally {
    const contexts = [erpContext, appContext, readerContext];
    await Promise.all(contexts.map(context => context.unrouteAll({ behavior: 'ignoreErrors' })));
    await Promise.all(contexts.map(context => context.close()));
  }
});
