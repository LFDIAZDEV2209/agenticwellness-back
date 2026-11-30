const { defineConfig } = require('@playwright/test');

const erp = process.env.COP_KAN130_ERP_DIR;
const app = process.env.COP_KAN130_APP_DIR;
if (!erp || !app || !process.env.COP_KAN131_TEST_DB_CONNECTION)
  throw new Error('Configura COP_KAN130_ERP_DIR, COP_KAN130_APP_DIR y COP_KAN131_TEST_DB_CONNECTION para KAN-149.');

const api = 'http://127.0.0.1:51490';
const erpUrl = 'http://127.0.0.1:51491';
const appUrl = 'http://127.0.0.1:51492';

module.exports = defineConfig({
  testMatch: ['kan149.spec.cjs', 'kan149-catalogs.spec.cjs'],
  workers: 1,
  timeout: 90_000,
  use: { baseURL: api, trace: 'retain-on-failure', screenshot: 'only-on-failure' },
  webServer: [{
    command: 'dotnet run -c Release --no-launch-profile --urls ' + api,
    url: api + '/fixture',
    timeout: 180_000,
    env: {
      Logging__LogLevel__Default: 'Warning',
      Motor365ContentReview__Enabled: 'true',
      Motor365ContentReview__Matrix__0__Area: 'nutrition',
      Motor365ContentReview__Matrix__0__OrganizationId: '14900000-0000-4000-8000-000000000001',
      Motor365ContentReview__Matrix__0__ProfessionalTypeId: '14900000-0000-4000-8000-000000000002',
      Motor365ContentReview__Matrix__0__StateId: '14900000-0000-4000-8000-000000000003',
      Motor365ContentReview__Matrix__0__LicenseType: 'StateLicense',
      ...Object.fromEntries(['exercise', 'legal'].flatMap((area, index) => Object.entries({
        Area: area,
        OrganizationId: '14900000-0000-4000-8000-000000000001',
        ProfessionalTypeId: '14900000-0000-4000-8000-00000000002' + (index + 1),
        StateId: '14900000-0000-4000-8000-000000000003',
        LicenseType: 'StateLicense',
      }).map(([key, value]) => ['Motor365ContentReview__Matrix__' + (index + 1) + '__' + key, value]))),
    },
  }, {
    command: 'node node_modules/next/dist/bin/next dev --webpack -H 127.0.0.1 -p 51491',
    cwd: erp,
    url: erpUrl + '/login',
    timeout: 180_000,
    env: { NEXT_PUBLIC_GATEWAY_URL: api, NEXT_TELEMETRY_DISABLED: '1' },
  }, {
    command: 'node node_modules/vite/bin/vite.js --host 127.0.0.1 --port 51492 --strictPort',
    cwd: app,
    url: appUrl,
    timeout: 180_000,
    env: { VITE_GATEWAY_BASE_URL: api, VITE_WEB_SAME_ORIGIN: 'true' },
  }],
});
