// Contrato HTTP de Acelerar sobre PostgreSQL: revisión, confirmación, límites y días anteriores intactos.
const { test, expect } = require('@playwright/test');

const log = (w, fields = {}) => ({ adh: .9, sleep: 7, energy: 4, pain: 0, sym: [], w, ex: 1, ...fields });
async function checked(response, code = 200) {
  expect(response.status(), await response.text()).toBe(code);
  return code === 204 ? undefined : response.json();
}

test('acelera desde mañana, respeta los límites y permite volver', async ({ request }) => {
  await checked(await request.post('/fixture/reset', { data: { postgres: true } }), 204);
  const app = await checked(await request.get('/fixture/session/app'));
  const headers = { Authorization: 'Bearer ' + app.accessToken };
  const moveTo = async day => checked(await request.put('/fixture/clock', {
    data: { instant: new Date(Date.UTC(2026, 0, day, 18)).toISOString() },
  }), 204);
  const review = async () => checked(await request.get('/api/v1/people/me/plan/pace', { headers }));
  const change = (to, ver, acknowledged = true) =>
    request.post('/api/v1/people/me/plan/pace', { headers, data: { to, ver, acknowledged } });
  const kcal = async day =>
    (await checked(await request.get('/api/v1/people/me/plan/' + day, { headers }))).nutrition.kcal;

  await moveTo(20);
  await checked(await request.put('/v1/people/' + app.patientId, {
    headers, data: { log: { 18: log(80), 19: log(79.8) } },
  }));

  const before = await review();
  expect(before).toMatchObject({ today: 20, fromDay: 21, accelerationsUsed: 0, accelerationsLimit: 2,
    current: { pace: 's' }, faster: { pace: 'm' }, fasterBlockers: [] });
  expect(before.faster.kcal).toBeLessThan(before.current.kcal);
  const today = await kcal(20);

  expect((await change('m', before.ver, false)).status()).toBe(400);
  expect((await change('m', before.ver + 7)).status()).toBe(409);
  const after = await checked(await change('m', before.ver));
  expect(after).toMatchObject({ ver: before.ver + 1, accelerationsUsed: 1, current: { pace: 'm' }, slower: { pace: 's' } });
  expect(after.fasterBlockers).toContain('cooldown');
  expect(await kcal(20)).toBe(today);

  const blocked = await change('max', after.ver);
  expect(await checked(blocked, 422)).toMatchObject({ error: 'pace_blocked' });

  await moveTo(21);
  expect(await kcal(21)).toBe(before.faster.kcal);
  expect(await kcal(20)).toBe(today);

  const slower = await checked(await change('s', (await review()).ver));
  expect(slower).toMatchObject({ current: { pace: 's' }, accelerationsUsed: 1 });
});
