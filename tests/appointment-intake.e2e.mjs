import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHmac, randomBytes, randomUUID } from "node:crypto";
import { once } from "node:events";
import { mkdtemp, readFile, rename, rm, writeFile } from "node:fs/promises";
import { createServer as createHttpServer } from "node:http";
import { createRequire } from "node:module";
import { createServer } from "node:net";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";

const repo = fileURLToPath(new URL("../", import.meta.url));
const app = process.env.COP_E2E_APP_DIR;
assert(app, "Set COP_E2E_APP_DIR to a checkout with Playwright installed");
const require = createRequire(join(resolve(app), "package.json"));
const { chromium, webkit } = require("playwright");
const { expect } = require("playwright/test");
const tmp = await mkdtemp(join(tmpdir(), "copp-appointment-intake-"));
const issuer = "copp-appointment-intake-e2e";
const secret = randomBytes(48).toString("hex");
const requestPath = "/api/v1/telemedicine/requests";
const capabilitiesPath = "/api/v1/telemedicine/capabilities";
const canonicalPath = "/api/v1/appointments";
const aliasPath = "/api/v1/telemedicine/appointments";
const requestId = randomUUID();
const services = [];
const erpSessions = new Set();
const auth = createHttpServer((request, response) => {
  const valid = request.method === "GET" && request.url === "/api/auth/session/validate"
    && erpSessions.has(request.headers.authorization);
  response.writeHead(valid ? 204 : 401).end();
});

function token(aud, permission) {
  const encode = (value) => Buffer.from(JSON.stringify(value)).toString("base64url");
  const header = encode({ alg: "HS256", typ: "JWT" });
  const claims = encode({
    iss: issuer, aud, sub: randomUUID(), permission,
    exp: Math.floor(Date.now() / 1000) + 300,
  });
  const content = `${header}.${claims}`;
  return `${content}.${createHmac("sha256", secret).update(content).digest("base64url")}`;
}

async function start(name, url, env) {
  const dll = join(repo, "src", "Services", name, "bin", "Debug", "net10.0", `${name}.dll`);
  const child = spawn("dotnet", [dll], {
    cwd: tmp,
    env: {
      PATH: process.env.PATH,
      DOTNET_ROOT: process.env.DOTNET_ROOT,
      ASPNETCORE_ENVIRONMENT: "Development",
      ASPNETCORE_URLS: url,
      ...env,
    },
    stdio: ["ignore", "pipe", "pipe"],
  });
  services.push(child);
  let logs = "";
  for (const stream of [child.stdout, child.stderr]) {
    stream.on("data", (buffer) => { logs += buffer.toString(); });
  }
  for (let attempt = 0; attempt < 100 && child.exitCode === null; attempt++) {
    const response = await fetch(`${url}/health`).catch(() => null);
    if (response?.ok) return;
    await delay(100);
  }
  throw new Error(`${name} did not start\n${logs}`);
}

async function localUrl() {
  const server = createServer().listen(0, "127.0.0.1");
  await once(server, "listening");
  const { port } = server.address();
  await new Promise((done) => server.close(done));
  return `http://127.0.0.1:${port}`;
}

async function setIntake(enabled) {
  const config = join(tmp, "appsettings.Development.json");
  await writeFile(`${config}.next`, JSON.stringify(
    enabled === undefined ? {} : { Telemedicine: { AppointmentIntakeEnabled: enabled } },
  ));
  await rename(`${config}.next`, config);
}

async function submitInSwagger(page, serviceUrl, route, method = "POST") {
  await page.goto(`${serviceUrl}/swagger/index.html`);
  const operation = page.locator(`.opblock-${method.toLowerCase()}`).filter({
    has: page.locator(`.opblock-summary-path[data-path="${route}"]`),
  });
  await operation.locator(".opblock-summary-control").click();
  await operation.getByRole("button", { name: "Try it out", exact: true }).click();
  if (method === "POST") await operation.locator("textarea").fill("null");
  const response = page.waitForResponse((reply) =>
    reply.request().method() === method && reply.url() === serviceUrl + route);
  await operation.getByRole("button", { name: "Execute", exact: true }).click();
  const reply = await response;
  await expect(operation.locator(".live-responses-table tbody .response-col_status")).toContainText(
    String(reply.status()),
  );
  return reply;
}

try {
  auth.listen(0, "127.0.0.1");
  await once(auth, "listening");
  const tele = await localUrl();
  const gateway = await localUrl();
  const gatewayExample = join(repo, "src", "Services", "CoppAddresd.Gateway", "appsettings.Example.json");
  const { ReverseProxy } = JSON.parse(await readFile(gatewayExample, "utf8"));
  for (const [name, cluster] of Object.entries(ReverseProxy.Clusters)) {
    cluster.Destinations = { local: { Address: name === "telemedicine" ? tele + "/" : "http://127.0.0.1:1/" } };
  }
  await writeFile(join(tmp, "appsettings.json"), JSON.stringify({ ReverseProxy }));
  await setIntake(undefined);
  await start("CoppAddresd.Telemedicine", tele, {
    ConnectionStrings__DefaultConnection: "Host=127.0.0.1;Port=1;Database=unused;Username=unused",
    Jwt__Issuer: issuer, Jwt__Secret: secret,
    Cache__Provider: "none",
    AuthService__BaseUrl: `http://127.0.0.1:${auth.address().port}`,
  });
  await start("CoppAddresd.Gateway", gateway, {});

  const engines = process.env.COP_E2E_BROWSER === "webkit" ? [webkit] :
    process.env.COP_E2E_BROWSER === "chromium" ? [chromium] : [chromium, webkit];
  const appToken = token("app");
  const erpToken = token("erp", ["Appointments.Schedule", "Appointments.RequestsConfirm"]);
  erpSessions.add(`Bearer ${erpToken}`);
  for (const engine of engines) {
    const browser = await engine.launch();
    try {
      const page = await browser.newPage({
        extraHTTPHeaders: { Authorization: `Bearer ${appToken}` },
      });
      const post = (path, access = appToken) => page.request.post(gateway + path, {
        headers: { Authorization: `Bearer ${access}`, "Content-Type": "application/json" },
        data: "null",
      });
      const capability = async (enabled) => {
        const response = await submitInSwagger(page, tele, capabilitiesPath, "GET");
        assert.equal(response.status(), 200);
        assert.match(response.headers()["cache-control"] ?? "", /no-store/);
        assert.deepEqual(await response.json(), { appointmentIntakeEnabled: enabled });
        for (const access of [appToken, erpToken]) {
          const proxied = await page.request.get(gateway + capabilitiesPath, {
            headers: { Authorization: `Bearer ${access}` },
          });
          assert.equal(proxied.status(), 200);
          assert.match(proxied.headers()["cache-control"] ?? "", /no-store/);
          assert.deepEqual(await proxied.json(), { appointmentIntakeEnabled: enabled });
        }
      };
      const capabilityRoute = await page.request.get(gateway + capabilitiesPath, {
        headers: { Authorization: `Bearer ${appToken}` },
      });
      assert.equal(capabilityRoute.status(), 200, "Clients can read the live intake capability");
      assert.equal((await page.request.get(gateway + capabilitiesPath, {
        headers: { Authorization: "Bearer invalid" },
      })).status(), 401, "Reading the flag does not bypass authentication");
      await capability(true);
      assert.equal((await submitInSwagger(page, tele, requestPath)).status(), 400,
        "Missing switch preserves request body validation");

      await setIntake(false);
      // Bound the wait for file-provider reload rather than restarting either process.
      await expect.poll(async () => (await post(requestPath)).status(), {
        timeout: 5000,
        message: "Disabled intake returns 410 instead of reaching body validation",
      }).toBe(410);

      await capability(false);
      const retired = await submitInSwagger(page, tele, requestPath);
      assert.equal(retired.status(), 410);
      const body = await retired.json();
      assert.equal(body.code, "appointment_intake_disabled");
      assert.match(retired.headers()["cache-control"] ?? "", /no-store/);

      for (const route of [canonicalPath, aliasPath]) {
        const response = await post(route, erpToken);
        assert.equal(response.status(), 410, route);
        assert.equal((await response.json()).code, "appointment_intake_disabled");
      }
      assert.equal((await post(requestPath, "invalid")).status(), 401,
        "Authentication remains in place when intake is paused");
      assert.equal((await post(`${requestPath}/${requestId}/confirm`, erpToken)).status(), 400,
        "Confirming a previous request still reaches normal body validation");
      assert.equal((await post(`${aliasPath}/${requestId}/cancel`, erpToken)).status(), 400,
        "Cancelling a previous appointment still reaches normal body validation");
      assert.equal((await page.request.get(`${tele}/health`)).status(), 200);

      await setIntake(true);
      await expect.poll(async () => (await post(aliasPath, erpToken)).status(), {
        timeout: 5000,
        message: "Re-enabling restores normal scheduling without a restart",
      }).toBe(400);
      assert.equal((await submitInSwagger(page, tele, requestPath)).status(), 400);
      await capability(true);
      console.log(`${engine.name()}: runtime capability, pause, existing operations, and live rollback passed`);
    } finally {
      await browser.close();
    }
  }
} finally {
  await Promise.all(services.map((child) => {
    if (child.exitCode !== null || child.signalCode !== null) return;
    const closed = once(child, "close");
    child.kill();
    return closed;
  }));
  if (auth.listening) await new Promise((done) => auth.close(done));
  await rm(tmp, { recursive: true, force: true });
}
