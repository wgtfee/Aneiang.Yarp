// Real Razor panel, translations, styles and browser modules; Gateway HTTP is mocked.
// Does not start or mutate a real Gateway/IAM instance.
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const assert = require('node:assert/strict');
const { chromium } = require('playwright');
const root = path.resolve(__dirname, '..');
const project = path.join(root, 'src/Aneiang.Yarp.Dashboard');
const assets = path.join(project, 'wwwroot');
const output = process.env.CONSOLE_QA_OUTPUT || path.join(root, 'docs/verification/2026-09-29');
fs.mkdirSync(output, { recursive: true });
const view = fs.readFileSync(path.join(project, 'Views/Dashboard/Routes.cshtml'), 'utf8');
const panel = view.slice(view.indexOf('<link rel="stylesheet"'), view.indexOf('@section Scripts'));
const pageScript = [...view.matchAll(/<script>([\s\S]*?)<\/script>/g)].map(m => m[1]).join('\n');
const layout = fs.readFileSync(path.join(project, 'Views/Shared/_DashboardLayout.cshtml'), 'utf8');
const layoutCss = [...layout.matchAll(/<style[^>]*>([\s\S]*?)<\/style>/g)].map(m => m[1].replaceAll('@@', '@')).join('\n');
const translations = Object.assign({}, ...fs.readdirSync(path.join(project, 'Infrastructure/I18n/zh-CN')).filter(x=>x.endsWith('.json')).map(x=>JSON.parse(fs.readFileSync(path.join(project, 'Infrastructure/I18n/zh-CN', x), 'utf8'))));
const scripts = ['utils', 'api', 'loading', 'state', 'dom', 'i18n', 'core', 'modals'].map(x=>'js/core/dashboard-'+x+'.js').concat('js/editors/dashboard-schema-validator.js', 'js/editors/dashboard-diff-panel.js', 'js/editors/console-route-editor.js', 'js/modules/dashboard-routes.js');
const styles = ['lib/bootstrap/css/bootstrap.min.css', 'lib/bootstrap-icons/bootstrap-icons.min.css', 'styles/console-tokens.css', 'styles/console-controls.css','styles/console-shell.css','styles/console-route-editor.css'];
const prefix = '/_content/Aneiang.Yarp.Dashboard/';
const html = '<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">'+styles.map(x=>'<link rel="stylesheet" href="'+prefix+x+'">').join('')+'<style>'+layoutCss+'</style></head><body class="console-ui" style="padding:24px;display:block"><main>'+panel+'</main><script>window.__dashboard='+JSON.stringify({basePath:'',currentPage:'routes',CURRENT_LOCALE:'zh-CN',I18N:translations}).replaceAll('<', '\\u003c')+'</script>'+scripts.map(x=>'<script src="'+prefix+x+'"></script>').join('')+'<script>DashboardI18n.init();'+pageScript+'</script></body></html>';
const allowed = new Set([...scripts,...styles,'styles/console-routes.css','RouteSchema.json','lib/bootstrap-icons/fonts/bootstrap-icons.woff2','lib/bootstrap-icons/fonts/bootstrap-icons.woff']);
const server = http.createServer((req, res) => {
  const url = new URL(req.url, 'http://localhost');
  if (url.pathname === '/fixture') { res.setHeader('Content-Type','text/html; charset=utf-8'); return res.end(html); }
  const relative = url.pathname.startsWith(prefix) ? url.pathname.slice(prefix.length) : '';
  if (!allowed.has(relative)) { res.statusCode=404; return res.end(); }
  res.setHeader('Content-Type',relative.endsWith('.css')?'text/css':relative.endsWith('.js')?'application/javascript':'font/woff2');
  res.end(fs.readFileSync(path.join(assets,relative)));
});
const baseRoutes = [
  {routeId:'production-get',clusterId:'MES',match:{path:'/production/{**path}',methods:['GET']},source:'config',order:1},
  {routeId:'dashboard-post',clusterId:'MES',match:{path:'/dashboard/{**path}',methods:['POST']},source:'dashboard',order:2},
  {routeId:'orphan-route',clusterId:'orphan"<&',match:{path:'/orphan',methods:['PATCH']},source:'dynamic',order:3},
  {routeId:'unbound-route',clusterId:null,match:{path:'/empty',methods:[]},source:'config',order:4}
];
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
let saves=[], saveStatus=200;
let routes=structuredClone(baseRoutes), clusters=[{clusterId:'MES'}], calls=0, plans=[];
const results=[];
(async()=>{
  await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
  const browser = await chromium.launch({channel:process.env.CONSOLE_QA_BROWSER || 'msedge',headless:true});
  const page = await browser.newPage({viewport:{width:1440,height:1000}});
  const errors=[]; page.on('pageerror', e=>errors.push(e.message));
  await page.route('**/api/**', async route=>{
    const endpoint = new URL(route.request().url()).pathname;
    if(endpoint.startsWith('/api/config/routes/')) { saves.push({body:route.request().postDataJSON(),headers:route.request().headers()}); await sleep(80); return route.fulfill({status:saveStatus,json:{code:saveStatus,message:saveStatus===200?'Saved':'Route conflict fixture'}}); }
    if(endpoint==='/api/clusters') return route.fulfill({json:clusters});
    if(endpoint==='/api/probe'){await sleep(150); return route.fulfill({json:[]}).catch(()=>{});}
    if(endpoint==='/api/routes') {
      calls++;
      const plan=plans.shift() || {}, body=structuredClone(plan.body ?? routes);
      if(plan.delay) await sleep(plan.delay);
      return route.fulfill({status:plan.status || 200,json:body}).catch(()=>{});
    }
    return route.fulfill({json:[]});
  });
  const check=async(name,fn)=>{await fn();results.push({name,status:'passed'});console.log('PASS '+name);};
  const refresh=()=>page.evaluate(()=>RoutesModule.loadRoutes(true));
  const shown=()=>page.locator('#route-tbody tr.route-row').count();
  const ready=()=>page.waitForFunction(()=>document.querySelector('#route-table-view').getAttribute('aria-busy')==='false');
  try {
    await page.goto('http://127.0.0.1:'+server.address().port+'/fixture');
    await ready();
    await check('真实列表与可访问标签、共享控件尺寸',async()=>{
      assert.equal(await shown(),4);
      assert.equal(await page.getByLabel('搜索路由',{exact:true}).count(),1);
      assert.equal(await page.getByLabel('来源',{exact:true}).count(),1);
      assert.equal(await page.locator('#route-search-input').evaluate(el=>el.getBoundingClientRect().height),38);
      assert.equal(await page.locator('#route-refresh-btn').evaluate(el=>el.getBoundingClientRect().height),38);
      await page.waitForFunction(()=>document.getAnimations().every(a=>a.playState!=='running' || a.effect.getComputedTiming().iterations===Infinity));
      await page.screenshot({path:path.join(output,'routes-desktop.png'),fullPage:true});
    });
    await check('实际嵌套 match 字段用于路径搜索与方法统计',async()=>{
      assert.match(await page.locator('#route-tbody').innerText(), /\/production\/\{\*\*path\}/);
      assert.equal(await page.locator('#route-method-select option[value="GET"]').innerText(), 'GET (1)');
      await page.locator('#route-search-input').fill('/production/');
      await page.waitForFunction(()=>document.querySelectorAll('#route-tbody tr.route-row').length===1);
      assert.match(await page.locator('#route-tbody').innerText(),/production-get/);
      await page.locator('#route-clear-btn').click();
    });
    await check('并发短请求不闪烁加载指示，已结束表格加载不能被延迟帧重开',async()=>{
      const result=await page.evaluate(async()=>{
        DashboardLoading.begin(); DashboardLoading.begin();
        const before=document.querySelector('#dashboard-global-loading-badge');
        const shown=before && getComputedStyle(before).opacity!=='0';
        DashboardLoading.end(); DashboardLoading.end();
        const container=document.getElementById('route-table-view');
        DashboardLoading.tableProgress(container,true);
        const bar=container.lastElementChild;
        DashboardLoading.tableProgress(container,false);
        await new Promise(requestAnimationFrame);
        return {shown:!!shown,opacity:bar.style.opacity};
      });
      assert.deepEqual(result,{shown:false,opacity:'0'});
    });
    await check('来源和方法筛选可清除，控件与状态同步',async()=>{
      for (const [id,value,count] of [['source','dashboard',1],['method','PATCH',1]]) {
        await page.locator('#route-'+id+'-select').selectOption(value);
        assert.equal(await shown(),count);
        assert.equal(await page.locator('#route-clear-btn').isVisible(),true);
        await page.locator('#route-clear-btn').click();
        assert.equal(await shown(),4);
        assert.equal(await page.locator('#route-'+id+'-select').inputValue(),'all');
      }
    });
    await check('无集群与孤立集群筛选、特殊字符选项安全',async()=>{
      await page.locator('#route-cluster-select').selectOption('(none)');
      assert.equal(await shown(),1);
      assert.match(await page.locator('#route-tbody').innerText(),/unbound-route/);
      await page.locator('#route-cluster-select').selectOption('orphan"<&');
      assert.equal(await shown(),1);
      assert.equal(await page.locator('#route-cluster-select option').count(),4);
      await page.locator('#route-clear-btn').click();
    });
    await check('清空与 Escape 取消搜索延迟任务，保持键盘焦点',async()=>{
      await page.locator('#route-search-input').fill('production');
      await page.locator('#route-clear-btn').click();
      await sleep(260);
      assert.equal(await shown(),4);
      assert.equal(await page.locator('#route-search-input').inputValue(),'');
      await page.locator('#route-search-input').fill('orphan');
      await page.locator('#route-search-input').press('Escape');
      await sleep(260);
      assert.equal(await shown(),4);
      assert.equal(await page.evaluate(()=>document.activeElement.id),'route-search-input');
    });
    await check('中文输入组合完成前不触发搜索',async()=>{
      await page.locator('#route-search-input').evaluate(el=>{
        el.dispatchEvent(new CompositionEvent('compositionstart'));
        el.value='orphan'; el.dispatchEvent(new InputEvent('input',{bubbles:true,isComposing:true}));
      });
      await sleep(260); assert.equal(await shown(),4);
      await page.locator('#route-search-input').dispatchEvent('compositionend');
      assert.equal(await shown(),1);
      await page.locator('#route-clear-btn').click();
    });
    await check('筛选无结果提供恢复操作，筛选不修改刷新时间',async()=>{
      const time=await page.locator('#route-refresh-time').innerText();
      await page.locator('#route-search-input').fill('missing-route');
      await page.getByText('没有符合筛选条件的路由',{exact:true}).waitFor();
      assert.equal(await page.locator('#route-refresh-time').innerText(),time);
      await page.locator('#route-tbody').getByRole('button',{name:translations['index.search.clear']}).click();
      assert.equal(await shown(),4);
    });
    await check('真实刷新更新数据、选项与计数，快捷键和外部刷新不读旧缓存',async()=>{
      routes=baseRoutes.concat({routeId:'new-route',clusterId:'NEW',match:{path:'/new',methods:['GET']},source:'dashboard'});
      clusters=[{clusterId:'MES'},{clusterId:'NEW'}];
      const before=calls;
      await page.locator('#route-refresh-btn').click(); await ready();
      assert.equal(calls,before+1); assert.equal(await shown(),5);
      assert.equal(await page.locator('#route-cluster-select option[value="NEW"]').innerText(),'NEW (1)');
      assert.match(await page.locator('#route-source-select option[value="dashboard"]').innerText(),/\(2\)/);
      await page.evaluate(()=>document.dispatchEvent(new CustomEvent('dashboard:shortcut:refresh'))); await ready();
      assert.equal(calls,before+2);
      await page.evaluate(()=>routesRefresh(document.getElementById('route-refresh-btn')));
      assert.equal(calls,before+3);
    });
    await check('并发刷新晚到响应不能覆盖较新的结果',async()=>{
      plans=[{delay:240,body:baseRoutes},{body:[{...baseRoutes[0],routeId:'latest-response'}]}];
      const before=calls;
      await page.evaluate(()=>{window.pendingRouteRefresh=RoutesModule.loadRoutes(true)});
      while(calls===before) await sleep(5);
      await refresh(); await sleep(280);
      assert.equal(await shown(),1);
      assert.match(await page.locator('#route-tbody').innerText(),/latest-response/);
      assert.equal(await page.locator('#route-table-view').getAttribute('aria-busy'),'false');
    });
    await check('请求取消与超时可区分',async()=>{
      const values=await page.evaluate(async()=>{
        const controller=new AbortController();
        const canceled=DashboardApi.get('/api/probe',null,{signal:controller.signal}).catch(e=>e.name);
        controller.abort();
        const timeout=DashboardApi.get('/api/probe',null,{timeout:10}).catch(e=>e.name);
        return Promise.all([canceled,timeout]);
      });
      assert.deepEqual(values,['AbortError','TimeoutError']);
    });
    await check('失败可重试，空数据与筛选无结果区分',async()=>{
      plans=[{status:503,body:{message:'fixture unavailable'}}];
      await refresh();
      assert.match(await page.locator('#route-tbody').innerText(),/fixture unavailable/);
      assert.equal(await page.locator('#route-tbody button').count(),1);
      routes=[];
      await page.locator('#route-tbody button').click(); await ready();
      assert.equal(await page.getByText(translations['index.route.empty'],{exact:true}).isVisible(),true);
      assert.equal(await page.locator('#route-tbody').getByRole('button',{name:translations['index.route.addAction']}).isVisible(),true);
    });
    await check('大列表渲染批次失效后不会混入新筛选结果',async()=>{
      routes=Array.from({length:360},(_,i)=>({...baseRoutes[0],routeId:'batch-'+i}));
      await refresh();
      await page.evaluate(()=>{
        RoutesModule.renderRoutes();
        DashboardState.set('filters.routes.search','no-such-route');
        RoutesModule.renderRoutes();
      });
      await sleep(200);
      assert.equal(await shown(),0);
      assert.equal(await page.getByText('没有符合筛选条件的路由',{exact:true}).isVisible(),true);
      await page.evaluate(()=>RoutesModule.clearFilters());
    });
    await check('模块清理取消未完成请求，重建后只响应一次刷新',async()=>{
      routes=baseRoutes; await refresh();
      plans=[{delay:200,body:[{...baseRoutes[0],routeId:'must-not-arrive'}]}];
      const before=calls;
      await page.evaluate(()=>{window.pendingRouteRefresh=RoutesModule.loadRoutes(true)});
      while(calls===before) await sleep(5);
      await page.evaluate(()=>RoutesModule.cleanup()); await sleep(230);
      assert.notEqual(await page.evaluate(()=>DashboardState.get('data.routes')[0].routeId),'must-not-arrive');
      await page.evaluate(async()=>{await RoutesModule.init();await RoutesModule.init();await RoutesModule.loadRoutes(true)});
      const after=calls;
      await page.evaluate(()=>document.dispatchEvent(new CustomEvent('dashboard:shortcut:refresh'))); await ready();
      assert.equal(calls,after+1);
    });
    await check('详情支持键盘展开与焦点恢复',async()=>{
      const button=page.locator('.route-expand').first();
      await button.focus(); await button.press('Enter');
      assert.equal(await page.locator('.route-expand').first().getAttribute('aria-expanded'),'true');
      assert.equal(await page.evaluate(()=>document.activeElement.classList.contains('route-expand')),true);
      await page.locator('.route-expand').first().press('Enter');
      assert.equal(await page.locator('.route-expand').first().getAttribute('aria-expanded'),'false');
    });
    await check('移动端筛选控件不溢出，表格保持独立滚动',async()=>{
      await page.setViewportSize({width:390,height:844});
      assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
      assert.equal(await page.getByLabel('搜索路由',{exact:true}).isVisible(),true);
      assert.equal(await page.locator('#route-tbody tr.route-row').evaluateAll(rows=>rows.every(row=>row.getBoundingClientRect().height<120)),true);
      assert.equal(await page.locator('#route-table-view .table-responsive').evaluate(el=>el.scrollWidth>el.clientWidth),true);
      await page.waitForFunction(()=>!document.querySelector('#dashboard-global-loading-badge') || getComputedStyle(document.querySelector('#dashboard-global-loading-badge')).opacity==='0');
      await page.screenshot({path:path.join(output,'routes-mobile.png'),fullPage:true});
    });
    await check('表单和 JSON 往返保留未知字段、显式 null、零值与数组顺序',async()=>{
      const data={ClusterId:'MES',Order:0,Match:{Path:'/advanced',Methods:['PATCH','GET'],Headers:[{Name:'x-stage',Values:['b','a'],Mode:'ExactHeader'}]},Metadata:{custom:'value'},Transforms:[{PathRemovePrefix:'/api'},{PathPrefix:'/v2'}],MaxRequestBodySize:null,FutureOption:{nested:null}};
      routes=[{...baseRoutes[0],nativeConfig:data,revision:'qa-revision'}]; await refresh();
      await page.evaluate(()=>RoutesModule.showEditModal('production-get'));
      await page.locator('#route-field-Match-Path').fill('/changed');
      await page.getByRole('button',{name:'高级 JSON',exact:true}).click();
      const draft=JSON.parse(await page.locator('#route-editor-json').inputValue());
      assert.deepEqual(draft,{...data,Match:{...data.Match,Path:'/changed'}});
      await page.getByRole('button',{name:'表单',exact:true}).click();
      await page.getByRole('button',{name:'高级 JSON',exact:true}).click();
      assert.deepEqual(JSON.parse(await page.locator('#route-editor-json').inputValue()),draft);
      await page.getByRole('button',{name:'取消',exact:true}).click(); await page.getByRole('button',{name:'放弃草稿',exact:true}).click();
    });
    await check('JSON 无效时禁止切回表单和提交，并保留草稿',async()=>{
      await page.evaluate(()=>RoutesModule.showEditModal('production-get'));
      await page.getByRole('button',{name:'高级 JSON',exact:true}).click(); await page.locator('#route-editor-json').fill('{ invalid');
      await page.getByRole('button',{name:'表单',exact:true}).click(); assert.equal(await page.locator('#route-editor-json').isVisible(),true);
      const before=saves.length; await page.getByRole('button',{name:'保存',exact:true}).click(); assert.equal(saves.length,before); assert.match(await page.locator('#route-editor-error').innerText(),/JSON/);
      await page.keyboard.press('Escape'); await page.getByRole('button',{name:'继续编辑',exact:true}).click(); assert.equal(await page.locator('#route-editor-json').inputValue(),'{ invalid');
      await page.keyboard.press('Escape'); await page.getByRole('button',{name:'放弃草稿',exact:true}).click();
    });
    await check('变更预览正确表达数组顺序和对象改为 null',async()=>{
      await page.evaluate(()=>RoutesModule.showEditModal('production-get')); await page.getByRole('button',{name:'高级 JSON',exact:true}).click();
      const draft=JSON.parse(await page.locator('#route-editor-json').inputValue()); draft.Transforms.reverse(); draft.FutureOption=null;
      await page.locator('#route-editor-json').fill(JSON.stringify(draft)); await page.getByRole('button',{name:'变更预览',exact:true}).click();
      assert.match(await page.locator('.route-editor-diff').innerText(),/Transforms/); assert.match(await page.locator('.route-editor-diff').innerText(),/FutureOption/);
      await page.keyboard.press('Escape'); await page.getByRole('button',{name:'放弃草稿',exact:true}).click();
    });
    await check('保存冲突携带版本、防重复提交，失败保留可核对重试',async()=>{
      routes=[{...baseRoutes[0],nativeConfig:{ClusterId:'MES',Order:0,Match:{Path:'/ok'}},revision:'qa-revision'}]; await refresh();
      await page.evaluate(()=>RoutesModule.showEditModal('production-get')); await page.locator('#route-field-Match-Path').fill('/save'); saveStatus=409; const before=saves.length;
      await page.getByRole('button',{name:'保存',exact:true}).click(); await page.getByText(/草稿已保留，可核对后重试/).waitFor();
      assert.equal(saves.length,before+1); assert.equal(saves.at(-1).headers['if-match'],'"qa-revision"'); assert.equal(saves.at(-1).body.Order,0); assert.equal(await page.locator('#route-field-Match-Path').inputValue(),'/save');
      saveStatus=200; await page.getByRole('button',{name:'保存',exact:true}).click(); await page.locator('#console-route-editor').waitFor({state:'detached'});
    });
    await check('路由编辑器手机端可见、无页面溢出、取消恢复焦点',async()=>{
      await page.locator('#route-search-input').focus(); await page.evaluate(()=>RoutesModule.showEditModal('production-get'));
      assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
      await page.screenshot({path:path.join(output,'route-editor-mobile.png'),fullPage:true});
      await page.keyboard.press('Escape'); assert.equal(await page.evaluate(()=>document.activeElement.id),'route-search-input');
    });
    assert.deepEqual(errors,[]);
    fs.writeFileSync(path.join(output,'routes-ui-results.json'),JSON.stringify({integration:'mock HTTP; real browser UI assets',passed:results.length,results,errors},null,2));
  } catch(error) { console.log('PAGE ERRORS',errors); await page.screenshot({path:path.join(output,'routes-failure.png'),fullPage:true}); throw error; } finally { await browser.close(); server.close(); }
})().catch(error=>{console.error(error);server.close();process.exitCode=1;});