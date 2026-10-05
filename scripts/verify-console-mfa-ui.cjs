// Real browser and shipped assets; IAM HTTP is an explicit isolated test double.
const fs = require('node:fs'), path = require('node:path'), http = require('node:http'), assert = require('node:assert/strict');
const { chromium } = require('playwright');
const root = path.resolve(__dirname, '..'), assets = path.join(root, 'src/Aneiang.Yarp.Dashboard/wwwroot');
const output = process.env.CONSOLE_QA_OUTPUT || path.join(root, 'docs/verification/2026-10-04/mfa'); fs.mkdirSync(output, { recursive: true });
const server = http.createServer((req, res) => {
  if (req.url === '/fixture') { res.setHeader('Content-Type', 'text/html; charset=utf-8'); return res.end('<!doctype html><html lang="zh-CN"><meta name="viewport" content="width=device-width,initial-scale=1"><link rel="stylesheet" href="/styles/console-password.css"><button id="trigger">登录</button><p id="error" role="alert"></p><script src="/js/console-mfa.js"></script></html>'); }
  if (!/^\/(js|styles)\/console-(mfa|password)\.(js|css)$/.test(req.url)) { res.statusCode = 404; return res.end(); }
  res.setHeader('Content-Type', req.url.endsWith('.css') ? 'text/css' : 'application/javascript'); res.end(fs.readFileSync(path.join(assets, req.url.slice(1))));
});
(async () => {
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const browser = await chromium.launch({ channel: process.env.CONSOLE_QA_BROWSER || 'msedge', headless: true });
  const page = await browser.newPage({ viewport: { width: 390, height: 844 } }); const results = [], errors = [], requests = []; let fail = false;
  page.on('pageerror', e => errors.push(e.message));
  await page.route('**/account/mfa/**', route => {
    requests.push({ url: route.request().url(), body: route.request().postDataJSON() });
    if (fail) return route.fulfill({ status: 400, json: { error: '验证码不正确' } });
    return route.fulfill({ json: route.request().url().endsWith('/enroll') ? { manualKey: 'FixtureSetupKey', authenticatorUri: 'otpauth://totp/Test?secret=TEST' } : { recoveryCodes: ['FixtureRecoveryCode'], requiresLogin: true } });
  });
  await page.route('**/platform/security/mfa/login', route => { requests.push({ url: route.request().url(), body: route.request().postDataJSON() }); return route.fulfill({ json: { authenticated: true } }); });
  async function start(enrollment) { await page.locator('#trigger').focus(); await page.evaluate(enrollment => { window.flow = window.IamMfa.handleLogin({ mfaRequired: true, enrollmentRequired: enrollment, challengeToken: 'fixture-ticket' }); }, enrollment); await page.locator('dialog[open] #mfa-code').waitFor(); }
  async function check(name, action) { await action(); results.push({ name, status: 'passed' }); console.log('PASS ' + name); }
  try {
    await page.goto('http://127.0.0.1:' + server.address().port + '/fixture');
    await check('注册错误保留输入，恢复码关闭后清除，手机无页面溢出', async () => {
      await start(true); await page.locator('#mfa-code').fill('123456'); fail = true; await page.locator('#mfa-submit').click();
      await page.locator('#mfa-error').filter({ hasText: '验证码不正确' }).waitFor(); assert.equal(await page.locator('#mfa-code').inputValue(), '123456');
      fail = false; await page.locator('#mfa-submit').click(); await page.getByText('FixtureRecoveryCode', { exact: true }).waitFor();
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
      await page.screenshot({ path: path.join(output, 'mfa-recovery-390.png') }); await page.getByRole('button', { name: '已保存，重新登录' }).click();
      assert.equal(await page.evaluate(() => window.flow), true); assert.equal(await page.locator('dialog').count(), 0);
      assert.ok(!(await page.content()).includes('FixtureRecoveryCode')); assert.ok(!(await page.content()).includes('FixtureSetupKey'));
      assert.equal(await page.evaluate(() => Object.values(localStorage).some(x => x.includes('Fixture'))), false);
    });
    await check('恢复码通过 Gateway MFA 登录代理，成功后继续 PKCE', async () => {
      await start(false); await page.locator('#mfa-recovery').check(); await page.locator('#mfa-code').fill('FixtureRecoveryCode'); await page.locator('#mfa-submit').click();
      assert.equal(await page.evaluate(() => window.flow), false); assert.equal(requests.at(-1).body.useRecoveryCode, true);
      assert.ok(requests.at(-1).url.endsWith('/platform/security/mfa/login')); assert.equal(await page.locator('dialog').count(), 0);
    });
    await check('Escape 取消并恢复焦点，不继续授权', async () => { await start(false); await page.keyboard.press('Escape'); assert.equal(await page.evaluate(() => window.flow), true); assert.equal(await page.evaluate(() => document.activeElement.id), 'trigger'); });
    assert.deepEqual(errors, []); fs.writeFileSync(path.join(output, 'results.json'), JSON.stringify({ testDouble: true, results, errors }, null, 2));
  } finally { await browser.close(); await new Promise(resolve => server.close(resolve)); }
})().catch(error => { console.error(error); process.exitCode = 1; });
