// Real Gateway host/Razor/static assets. IAM HTTP is intercepted only for page interaction checks.
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const { chromium } = require('playwright');
const base = process.env.CONSOLE_QA_BASE_URL; if (!base) throw new Error('CONSOLE_QA_BASE_URL is required for the isolated real Gateway host.');
const output = process.env.CONSOLE_QA_OUTPUT || path.resolve(__dirname, '../docs/verification/2026-10-04/shell'); fs.mkdirSync(output, { recursive: true });
(async () => {
  const browser = await chromium.launch({ channel: process.env.CONSOLE_QA_BROWSER || 'msedge', headless: true });
  const context = await browser.newContext(), page = await context.newPage({ viewport: { width: 1440, height: 960 } }), errors = [], results = [];
  page.on('pageerror', e => errors.push(e.message));
  await context.addInitScript(() => localStorage.setItem('industrial_access_token', 'shell-component-fixture'));
  await context.route('**/api/iam/**', route => { const pathname = new URL(route.request().url()).pathname; return route.fulfill({ json: pathname.endsWith('/capabilities') ? ['IAM.Administration'] : { items: [], total: 0, page: 1, pageSize: 25 } }); });
  async function check(name, fn) { await fn(); results.push({ name, status: 'passed' }); console.log('PASS ' + name); }
  try {
    const response = await page.goto(base + '/platform/security'); assert.equal(response.status(), 200); await page.locator('#user-create').waitFor();
    await check('真实 Razor 共用导航、顶部栏、样式和脚本，无重复外壳', async () => {
      assert.equal(await page.locator('#sidebar').count(), 1); assert.equal(await page.locator('.main-content').count(), 1); assert.equal(await page.locator('link[href*="console-shell.css"]').count(), 1);
      await page.locator('.section-header').filter({ hasText: '网关管理' }).focus(); await page.keyboard.press('Enter'); assert.equal(await page.locator('.section-header').filter({ hasText: '网关管理' }).getAttribute('aria-expanded'), 'true');
    });
    await check('四种视口没有页面溢出，移动导航可用键盘关闭', async () => {
      for (const width of [1440, 1024, 768, 390]) {
        await page.setViewportSize({ width, height: 960 }); assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), 'Overflow at ' + width);
        if (width <= 768) { await page.locator('#hamburger-btn').click(); assert.equal(await page.locator('#hamburger-btn').getAttribute('aria-expanded'), 'true'); for (let i = 0; i < 20; i++) await page.keyboard.press('Tab'); assert.equal(await page.evaluate(() => document.getElementById('sidebar').contains(document.activeElement)), true); await page.keyboard.press('Escape'); assert.equal(await page.locator('#hamburger-btn').getAttribute('aria-expanded'), 'false'); }
        await page.screenshot({ path: path.join(output, 'app-shell-' + width + '.png'), fullPage: true });
      }
    });
    await check('公共 Toast 使用文本渲染且复用单个容器', async () => {
      await page.evaluate(() => window.showToast('<img src=x onerror="window.__injected=1">', 'error')); assert.equal(await page.locator('#toast-container').count(), 1); assert.equal(await page.locator('#toast-container img').count(), 0); assert.equal(await page.evaluate(() => window.__injected), undefined); assert.equal(await page.getByRole('button', { name: '关闭通知', exact: true }).count(), 1); await page.getByRole('button', { name: '关闭通知', exact: true }).click();
    });
    await check('公共外壳使用现有语言 cookie', async () => {
      await context.addCookies([{ name: 'dashboard_locale', value: 'en-US', url: base }]); await page.reload(); assert.equal(await page.locator('html').getAttribute('lang'), 'en-US'); assert.ok(await page.locator('.section-header').filter({ hasText: 'Gateway' }).count());
    });
    assert.deepEqual(errors, []); fs.writeFileSync(path.join(output, 'results.json'), JSON.stringify({ realGatewayHost: true, iamTestDouble: true, results, errors }, null, 2));
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; });
