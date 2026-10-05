// Real browser + repository assets; IAM HTTP is an isolated test double.
const fs = require('node:fs'), path = require('node:path'), http = require('node:http'), assert = require('node:assert/strict');
const { chromium } = require('playwright');
const root = path.resolve(__dirname, '..'), assets = path.join(root, 'src/Aneiang.Yarp.Dashboard/wwwroot');
const output = process.env.CONSOLE_QA_OUTPUT || path.join(root, 'docs/verification/2026-10-04/registry');
fs.mkdirSync(output, { recursive: true });
const html = require('./render-security-fixture.cjs')(root);
const server = http.createServer((req, res) => {
  if (req.url === '/fixture') { res.setHeader('Content-Type', 'text/html; charset=utf-8'); return res.end(html); }
  const prefix = '/_content/Aneiang.Yarp.Dashboard/', relative = req.url?.startsWith(prefix) ? req.url.slice(prefix.length) : '';
  if (!/^(js|styles)\/[a-z0-9-]+\.(js|css)$/.test(relative)) { res.statusCode = 404; return res.end(); }
  const file = path.join(assets, relative); if (!fs.existsSync(file)) { res.statusCode = 404; return res.end(); }
  res.setHeader('Content-Type', relative.endsWith('.css') ? 'text/css' : 'application/javascript'); res.end(fs.readFileSync(file));
});
(async () => {
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const browser = await chromium.launch({ channel: process.env.CONSOLE_QA_BROWSER || 'msedge', headless: true });
  const page = await browser.newPage({ viewport: { width: 1440, height: 960 } });
  const errors = [], mutations = [], results = []; let editable = true, failSave = false;
  const client = { clientId: 'sync', displayName: 'MES Sync', clientType: 'Confidential', applicationId: 'app', purpose: 'ResourceSync', owner: 'Owner', resourceSystemCode: 'MES', revision: 2, enabled: true };
  const batch = items => ({ items, total: items.length, page: 1, pageSize: 25 });
  page.on('pageerror', e => errors.push(e.message));
  await page.addInitScript(() => localStorage.setItem('industrial_access_token', 'isolated-registry-fixture'));
  await page.route('**/api/iam/**', async route => {
    const req = route.request(), url = new URL(req.url()), endpoint = url.pathname.slice('/api/iam'.length);
    if (req.method() !== 'GET') {
      mutations.push({ endpoint, body: req.postDataJSON() });
      if (failSave) return route.fulfill({ status: 409, json: { error: '版本冲突', traceId: 'fixture-trace' } });
      if (endpoint.endsWith('/rotate-secret')) return route.fulfill({ json: { clientId: 'sync', secret: 'FixtureOnceSecret', expiresAt: '2027-01-01', revision: 3 } });
      return route.fulfill({ json: { client: { registration: client } } });
    }
    if (endpoint === '/capabilities') return route.fulfill({ json: editable ? ['IAM.Administration'] : ['Platform.Client.View'] });
    if (endpoint === '/v2/users') return route.fulfill({ json: batch([]) });
    if (endpoint === '/users') return route.fulfill({ json: [] });
    if (endpoint === '/registry/clients/sync') return route.fulfill({ json: { registration: client, protocolState: 'Present', redirectUris: [], postLogoutRedirectUris: [], scopes: ['iam.resources.sync'] } });
    if (endpoint === '/registry/clients') return route.fulfill({ json: batch([client]) });
    if (endpoint === '/registry/systems') return route.fulfill({ json: batch([{ code: 'MES', name: '生产系统', enabled: true }]) });
    if (endpoint === '/registry/applications') return route.fulfill({ json: batch([{ id: 'app', code: 'MES_APP', systemCode: 'MES', name: 'MES 应用', enabled: true, kind: 'Web', revision: 1, owner: 'Owner', environment: 'Test' }]) });
    if (endpoint === '/registry/clients/reconciliation') return route.fulfill({ json: batch([{ clientId: 'orphan', state: 'MissingMirror', enabled: false }]) });
    if (endpoint === '/v2/roles') return route.fulfill({ json: batch([{ id: 'role-id', code: 'READER', name: '读者', scopeType: 'System', systemCode: 'MES', enabled: true, revision: 1 }]) });
    if (endpoint === '/v2/audit') return route.fulfill({ json: batch([{ action: 'Client.SecretRotated', objectType: 'Client', objectId: 'sync', createdAt: '2026-10-04', traceId: 'test-trace', afterJson: '{"reason":"test"}' }]) });
    return route.fulfill({ json: [] });
  });
  async function check(name, fn) { await fn(); results.push({ name, status: 'passed' }); console.log('PASS ' + name); }
  try {
    await page.goto('http://127.0.0.1:' + server.address().port + '/fixture');
    await page.locator('[data-view="clients"]').click();
    await page.getByRole('button', { name: '注册 Client', exact: true }).waitFor();
    await check('Client 编辑、版本冲突保留输入和 TraceId', async () => {
      await page.getByRole('button', { name: '编辑', exact: true }).click();
      await page.locator('#fld_displayName').fill('Changed'); failSave = true;
      await page.locator('#formDialogOk').click();
      await page.locator('#formDialogError').filter({ hasText: 'fixture-trace' }).waitFor();
      assert.equal(await page.locator('#fld_displayName').inputValue(), 'Changed');
      assert.equal(mutations.at(-1).body.expectedRevision, 2);
      assert.deepEqual(mutations.at(-1).body.scopes, ['iam.resources.sync']);
      failSave = false; await page.locator('#formDialogCancel').click();
    });
    await check('密钥只显示一次，关闭清除 DOM', async () => {
      await page.getByRole('button', { name: '轮换密钥' }).click(); await page.locator('#fld_reason').fill('Periodic');
      await page.locator('#formDialogOk').click(); await page.locator('#alertDialog[open]').waitFor();
      assert.match(await page.locator('#alertDialogMessage').textContent(), /FixtureOnceSecret/);
      await page.locator('#alertDialogOk').click(); await page.waitForFunction(() => document.getElementById('alertDialogMessage').textContent === '');
    });
    await check('只读账号不显示注册、编辑、轮换按钮', async () => {
      editable = false; await page.locator('#refresh').click(); await page.getByText('MES Sync', { exact: true }).waitFor();
      assert.equal(await page.locator('#registryCreate').count(), 0);
      assert.equal(await page.locator('#content [data-action]').count(), 0); editable = true;await page.locator('#refresh').click();await page.locator('[data-view="systems"]:not([hidden])').waitFor();
    });
    await check('系统、应用、作用域角色和对账页面可操作', async () => {
      for (const view of ['systems', 'applications', 'roles', 'reconciliation']) {
        await page.locator('[data-view="' + view + '"]').click(); await page.locator('#registrySearch').waitFor();
        await page.waitForFunction(()=>document.getElementById('content').getAttribute('aria-busy')==='false');
        const rows=view==='roles'?page.locator('#content .registry-role-card'):page.locator('#content tbody tr');
        assert.equal(await rows.count(), 1, view + ': ' + await page.locator('#error').innerText());
      }
      await page.getByRole('button', { name: '恢复为停用镜像' }).click();
      await page.locator('#fld_reason').fill('Reviewed'); await page.locator('#formDialogOk').click();
      await page.locator('#formDialog[open]').waitFor({ state: 'hidden' });
      assert.equal(mutations.at(-1).endpoint, '/registry/clients/orphan/repair-mirror');
    });
    await check('搜索请求、窄视口和键盘关闭', async () => {
      await page.locator('[data-view="applications"]').click(); await page.locator('#registryCreate').click();
      await page.locator('#formDialog[open]').waitFor(); await page.keyboard.press('Escape');
      assert.equal(await page.locator('#formDialog').evaluate(x => x.open), false);
      for (const width of [1440, 1024, 768, 390]) {
        await page.setViewportSize({ width, height: 960 }); await page.screenshot({ path: path.join(output, 'registry-' + width + '.png'), fullPage: true });
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), 'Page overflow at ' + width);
      }
    });
    assert.deepEqual(errors, []); fs.writeFileSync(path.join(output, 'results.json'), JSON.stringify({ testDouble: true, results, errors }, null, 2));
  } finally { await browser.close(); await new Promise(resolve => server.close(resolve)); }
})().catch(error => { console.error(error); process.exitCode = 1; });
