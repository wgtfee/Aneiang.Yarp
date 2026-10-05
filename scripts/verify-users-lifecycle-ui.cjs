// Repository UI in Edge, with explicit IAM HTTP test doubles. No live mail or business accounts.
const fs = require('node:fs'), path = require('node:path'), http = require('node:http'), assert = require('node:assert/strict');
const { chromium } = require('playwright');
const root = path.resolve(__dirname, '..'), assets = path.join(root, 'src/Aneiang.Yarp.Dashboard/wwwroot');
const output = process.env.CONSOLE_QA_OUTPUT || path.join(root, 'docs/verification/2026-10-04/users-lifecycle'); fs.mkdirSync(output, { recursive: true });
const html = require('./render-security-fixture.cjs')(root);
const server = http.createServer((req, res) => {
  if (req.url === '/fixture') { res.setHeader('Content-Type', 'text/html; charset=utf-8'); return res.end(html); }
  const prefix = '/_content/Aneiang.Yarp.Dashboard/', relative = req.url?.startsWith(prefix) ? req.url.slice(prefix.length) : '';
  if (!/^(js|styles)\/[a-z0-9-]+\.(js|css)$/.test(relative) || !fs.existsSync(path.join(assets, relative))) { res.statusCode = 404; return res.end(); }
  res.setHeader('Content-Type', relative.endsWith('.css') ? 'text/css' : 'application/javascript'); res.end(fs.readFileSync(path.join(assets, relative)));
});
(async () => {
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const browser = await chromium.launch({ channel: process.env.CONSOLE_QA_BROWSER || 'msedge', headless: true });
  const page = await browser.newPage({ viewport: { width: 1440, height: 960 } }), errors = [], results = [], mutations = []; let failProfile = true, editable = true;
  page.on('pageerror', e => errors.push(e.message)); await page.addInitScript(() => localStorage.setItem('industrial_access_token', 'fixture-token'));
  const batch = items => ({ items, total: items.length, page: 1, pageSize: 25 }), user = { id: 'user-id', userName: 'operator', displayName: '操作员', source: 'Platform', status: 'Active', enabled: true, permissionVersion: 2 };
  await page.route('**/api/iam/**', async route => {
    const req = route.request(), url = new URL(req.url()), endpoint = url.pathname.slice('/api/iam'.length);
    if (req.method() !== 'GET') {
      const body = req.postDataJSON(); mutations.push({ endpoint, body });
      if (endpoint.endsWith('/profile') && failProfile) return route.fulfill({ status: 409, json: { error: '资料已变化', traceId: 'profile-trace' } });
      if (endpoint === '/authorization/explain') return route.fulfill({ json: { allowed: true, reasonCode: 'Allowed', version: 2, sourceRoles: [{ id: 'r-mes', name: 'MES 读者', scopeType: 'System' }], traceId: 'explain-trace' } });
      if (endpoint === '/operations/archives') {
        const payload = '[]', hash = require('node:crypto').createHash('sha256').update(payload).digest('hex').toUpperCase(); return route.fulfill({ json: { id: 'archive-id', kind: body.kind, cutoff: body.cutoff, manifestHash: hash, count: 0, payload } });
      }
      if (endpoint.endsWith('/revoke')) return route.fulfill({ json: { currentSessionRevoked: false, revokedCount: 1 } });
      return route.fulfill({ status: 204 });
    }
    if (endpoint === '/capabilities') return route.fulfill({ json: editable ? ['IAM.Administration'] : ['Platform.User.View'] });
    if (endpoint === '/v2/users') return route.fulfill({ json: batch([user]) });
    if (endpoint === '/v2/users/user-id') return route.fulfill({ json: { user, updatedAt: '2026-10-04T00:00:00Z', emailVerified: false, mfaEnabled: true } });
    if (endpoint === '/v2/roles') return route.fulfill({ json: batch([{ id: 'r-mes', code: 'READER', name: 'MES 读者', scopeType: 'System', systemCode: 'MES', enabled: true }, { id: 'r-iot', code: 'READER', name: 'IOT 读者', scopeType: 'System', systemCode: 'IOT', enabled: true }]) });
    if (endpoint === '/v2/users/user-id/roles') return route.fulfill({ json: ['r-mes'] });
    if (endpoint === '/registry/systems') return route.fulfill({ json: batch([{ code: 'MES', name: '生产系统', enabled: true }]) });
    if (endpoint === '/users/user-id/system-access') return route.fulfill({ json: [] });
    if (endpoint === '/users/user-id/sessions') return route.fulfill({ json: { ...batch([{ id: 'session-id', userAgent: 'fixture', status: 'Active', expiresAt: '2027-01-01', canRevoke: editable }]), canRevokeAll: editable } });
    if (endpoint === '/identity-links/') return route.fulfill({ json: batch([{ id: 'link-id', systemCode: 'MES', provider: 'Local', externalSubject: 'local-user', iamUserId: 'user-id', status: 'Active', revision: 4, reason: '核验' }]) });
    if (endpoint === '/operations/diagnostics') return route.fulfill({ json: { auditCount: 1, activeSessions: 1, auditRetentionDays: 365, sessionRetentionDays: 90, accountMailConfigured: false, requireAdministratorMfa: true, accountDeliveries: [], serverTime: '2026-10-04' } });
    return route.fulfill({ json: [] });
  });
  async function check(name, fn) { await fn(); results.push({ name, status: 'passed' }); console.log('PASS ' + name); }
  async function open() { await page.getByRole('button', { name: '查看详情' }).click(); await page.locator('#user-profile').waitFor(); }
  try {
    await page.goto('http://127.0.0.1:' + server.address().port + '/fixture');
    await check('资料冲突保留输入与版本，未保存关闭需确认', async () => {
      await open(); await page.locator('[name=displayName]').fill('未保存资料'); await page.getByRole('button', { name: '保存资料' }).click();
      await page.locator('#user-panel [role=alert]').filter({ hasText: 'profile-trace' }).waitFor(); assert.equal(await page.locator('[name=displayName]').inputValue(), '未保存资料');
      assert.equal(mutations.at(-1).body.expectedUpdatedAt, '2026-10-04T00:00:00Z'); await page.locator('#user-close').click(); await page.locator('#confirmDialogCancel').click(); assert.equal(await page.locator('.console-drawer').evaluate(x => x.open), true);
      await page.locator('#user-close').click(); await page.locator('#confirmDialogOk').click(); await page.locator('.console-drawer').waitFor({ state: 'detached' });
    });
    await check('同编码角色按稳定 ID 保存', async () => {
      await open(); await page.getByRole('tab', { name: '角色', exact: true }).click(); await page.locator('input[value=r-iot]').check(); await page.getByRole('button', { name: '保存角色绑定' }).click();
      await page.waitForFunction(() => document.getElementById('user-panel').getAttribute('aria-busy') === 'false'); assert.deepEqual(mutations.at(-1).body.roleIds.sort(), ['r-iot', 'r-mes']);
    });
    await check('权限解释包含来源角色、版本和 TraceId', async () => {
      await page.getByRole('tab', { name: '有效权限', exact: true }).click(); await page.locator('[name=permissionCode]').fill('MES.Read'); await page.getByRole('button', { name: '解释有效权限' }).click();
      await page.locator('#explain-result').filter({ hasText: 'explain-trace' }).waitFor(); assert.equal(mutations.at(-1).body.userId, 'user-id');
    });
    await check('会话撤销捕获当前用户和会话 ID', async () => {
      await page.getByRole('tab', { name: '会话', exact: true }).click(); await page.locator('[data-session=session-id]').click(); await page.locator('#fld_reason').fill('核验后撤销'); await page.locator('#formDialogOk').click(); await page.locator('#formDialog').waitFor({ state: 'hidden' });
      assert.equal(mutations.at(-1).endpoint, '/users/user-id/sessions/session-id/revoke');
    });
    await check('抽屉四种视口、焦点限制和关闭返回列表', async () => {
      await page.getByRole('tab', { name: '资料', exact: true }).click();
      for (const width of [1440, 1024, 768, 390]) { await page.setViewportSize({ width, height: 960 }); assert.ok(await page.locator('.console-drawer').evaluate(x => x.getBoundingClientRect().right <= innerWidth + 1)); await page.screenshot({ path: path.join(output, 'user-drawer-' + width + '.png') }); }
      for (let i = 0; i < 12; i++) await page.keyboard.press('Tab'); assert.equal(await page.evaluate(() => document.querySelector('.console-drawer').contains(document.activeElement)), true); await page.keyboard.press('Escape');
    });
    await check('只读详情没有资料、密码、MFA 和角色写操作', async () => {
      editable = false; await page.locator('#refresh').click(); await open(); assert.equal(await page.getByRole('button', { name: '保存资料' }).count(), 0); await page.getByRole('tab', { name: '账号恢复' }).click(); assert.equal(await page.locator('#user-panel button').count(), 0); await page.keyboard.press('Escape'); editable = true;
    });
    await check('重新绑定携带版本与核对原因', async () => {
      await page.locator('[data-view=migrations]').click(); await page.getByRole('button', { name: '重新绑定' }).click(); await page.locator('#fld_iamUserId').fill('new-user-id'); await page.locator('#fld_reason').fill('重新核验'); await page.locator('#formDialogOk').click(); await page.locator('#formDialog').waitFor({ state: 'hidden' }); assert.equal(mutations.at(-1).body.expectedRevision, 4); assert.equal(mutations.at(-1).endpoint, '/identity-links/link-id/rebind');
    });
    await check('归档核对前不清理，确认包含已导出摘要', async () => {
      await page.locator('[data-view=operations]').click(); await page.getByRole('button', { name: '准备并下载归档' }).click(); await page.locator('#formDialogOk').click(); await page.locator('#formDialog').waitFor({ state: 'hidden' });
      await page.getByRole('button', { name: '确认已保存后清理' }).click(); await page.locator('#fld_archiveLocation').fill('受控测试归档'); const before = mutations.length; await page.locator('#formDialogOk').click(); await page.locator('#formDialogError').filter({ hasText: '请先完成受控保存' }).waitFor(); assert.equal(mutations.length, before);
      await page.locator('#fld_confirmed').selectOption('true'); await page.locator('#formDialogOk').click(); await page.locator('#formDialog').waitFor({ state: 'hidden' }); assert.equal(mutations.at(-1).endpoint, '/operations/archives/archive-id/confirm'); assert.equal(mutations.at(-1).body.manifestHash.length, 64);
    });
    assert.deepEqual(errors, []); fs.writeFileSync(path.join(output, 'results.json'), JSON.stringify({ testDouble: true, results, errors }, null, 2));
  } finally { await browser.close(); await new Promise(resolve => server.close(resolve)); }
})().catch(error => { console.error(error); process.exitCode = 1; });
