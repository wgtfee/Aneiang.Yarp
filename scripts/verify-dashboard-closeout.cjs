// Real Edge + repository assets; HTTP responses below are fixtures, not site integration evidence.
const fs = require('node:fs'), path = require('node:path'), http = require('node:http'), assert = require('node:assert/strict');
const { chromium } = require('playwright');
const assets = path.resolve(__dirname, '../src/Aneiang.Yarp.Dashboard/wwwroot');
const output = process.env.CONSOLE_QA_OUTPUT || path.resolve(__dirname, '../docs/verification/2026-10-05/dashboard-closeout');
fs.mkdirSync(output, { recursive: true });
const translations = Object.assign({}, ...fs.readdirSync(path.resolve(assets, '../Infrastructure/I18n/en-US')).filter(x => x.endsWith('.json')).map(x => JSON.parse(fs.readFileSync(path.resolve(assets, '../Infrastructure/I18n/en-US', x)))));
const ids = ['circuit-content','plugin-content','policy-content','health-content','notif-history-list','notif-channels-list','notif-rules-list','notif-total-count','log-history-entries','log-entries','log-scroll-container','stats-last-updated','stat-total-requests','stat-success-rate','stat-avg-latency','stat-rpm','top-routes-tbody','top-clusters-tbody','log-settings-content','history-content','history-detail-panel','deployment-content'];
const scripts = ['lib/bootstrap/js/bootstrap.bundle.min.js', ...['utils','api','loading','state','dom','i18n','core','modals'].map(x => 'js/core/dashboard-'+x+'.js'), ...['circuits','plugins','policies','notifications','healthcheck','logs','stats-page','log-settings','ai-settings','history','deployment'].map(x => 'js/modules/dashboard-'+x+'.js')];
const views=path.resolve(assets,'../Views/Dashboard');
const wafView=fs.readFileSync(path.join(views,'Waf.cshtml'),'utf8');
const wafMarkup=wafView.slice(wafView.indexOf('<div class="card-panel mb-4">'),wafView.indexOf('@section Scripts'));
const wafScript=wafView.match(/<script>\s*(window\.DashboardWafSettings[\s\S]*?)<\/script>/)[1];
const aiView=fs.readFileSync(path.join(views,'AISettings.cshtml'),'utf8');
const aiMarkup=aiView.slice(aiView.indexOf('<div class="card-panel mb-4">'),aiView.indexOf('@section Scripts'));
const html = '<!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><link rel="stylesheet" href="/lib/bootstrap/css/bootstrap.min.css"><body><main>'+ids.map(id => '<div id="'+id+'"'+(id==='log-scroll-container'?' style="height:500px;overflow:auto"':'')+'></div>').join('')+['qps-chart','latency-chart','error-chart','status-chart'].map(id => '<div><canvas id="'+id+'"></canvas></div>').join('')+'<div class="modal" id="policyModal"><div class="modal-dialog"><div class="modal-content"></div></div></div><button id="stats-refresh-btn">Refresh</button><input type="radio" name="timeRange" value="15"><input type="radio" name="timeRange" value="60"><button id="mutate" data-gateway-edit>Edit</button>'+wafMarkup+aiMarkup+'</main><script>window.__dashboard={basePath:"",CURRENT_LOCALE:"en-US",I18N:'+JSON.stringify(translations).replace(/</g,'\\u003c')+'}; window.Chart=class {constructor(canvas,options){this.canvas=canvas;this.options=options;} destroy(){this.destroyed=true;}};</script>'+scripts.map(x => '<script src="/'+x+'"></script>').join('')+'<script>'+wafScript+'DashboardI18n.init();DashboardApi.init();DashboardState.init();</script></body></html>';
let failure = false, slow = false, statsFailure = false, trafficFailure = false, failureStatus = 403, writes = [], multipart = '';
const server = http.createServer(async (req,res) => {
  const url = new URL(req.url,'http://localhost');
  if (url.pathname==='/') { res.setHeader('Content-Type','text/html; charset=utf-8'); return res.end(url.searchParams.has('expired')?'<!doctype html><html><body>Login entry</body></html>':html); }
  if (url.pathname.startsWith('/api/')) {
    let body=''; for await(const chunk of req) body+=chunk;
    if (!['GET','HEAD'].includes(req.method)) writes.push({path:url.pathname,method:req.method,body});
    if(url.pathname==='/api/upload') multipart=req.headers['content-type']+'\n'+body;
    if(slow||url.pathname==='/api/slow') await new Promise(resolve=>setTimeout(resolve,200));
    res.setHeader('Content-Type','application/json');
    if(failure||(statsFailure&&url.pathname==='/api/stats')||(trafficFailure&&url.pathname==='/api/operations/traffic')) { res.statusCode=failureStatus;return res.end(JSON.stringify({message:'Fixture denied',traceId:'fixture-trace'})); }
    const logSettings={logPersistenceEnabled:true,logMetaRetentionDays:30,logBodyRetentionDays:7,enableProxyRequestBodyCapture:false,enableProxyResponseBodyCapture:false,logMaxBodyLength:4096,enableLogSampling:true,logSamplingRate:0,logErrorsOnly:false,minLogLevel:'Information',logBufferCapacity:1024};
    const fixtures = {'/api/ai/status':{available:true,enabled:true,allowCustomProvider:false},'/api/ai/settings':{enabled:true,provider:'openai',temperature:0,baseUrl:'https://api.openai.com/v1'},'/api/ai/analysis':[], '/api/config/waf':{enabled:true,enableSqlInjectionDetection:true,enableXssDetection:true,enablePathTraversalDetection:true,enableIpCheck:true,enableRequestSizeValidation:false},'/api/logs/settings':logSettings,'/api/logs/settings/reset':logSettings,'/api/config/history':[], '/api/deployment/summary':{mode:'Gateway',processStart:new Date().toISOString(),uptimeSeconds:10,healthCheck:{enabled:true},endpoints:[]},'/api/circuit-breaker/status':[], '/api/plugins':[], '/api/policies/routes':[], '/api/policies/clusters':[], '/api/health-check/status':[], '/api/health-check/clusters':[], '/api/stats':{totalRequests:42,successRate:99,avgLatency:8,requestsPerMin:3}, '/api/operations/traffic':{labels:[],qps:[]}, '/api/notifications/history':{entries:[],total:0,page:1}, '/api/notifications/settings':{channels:[],rules:[],globalSettings:{}}, '/api/logs/stats':{persistenceEnabled:true}, '/api/logs':{entries:[]}};
    return res.end(JSON.stringify(fixtures[url.pathname]??{}));
  }
  const file=path.resolve(assets,decodeURIComponent(url.pathname).slice(1));
  if(!file.startsWith(assets+path.sep)||!fs.existsSync(file)){res.statusCode=404;return res.end();}
  res.setHeader('Content-Type',file.endsWith('.js')?'application/javascript':file.endsWith('.css')?'text/css':'application/octet-stream');res.end(fs.readFileSync(file));
});
(async()=>{
  await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
  const browser=await chromium.launch({channel:'msedge',headless:true}),page=await browser.newPage(),results=[],errors=[];
  page.on('pageerror',error=>{errors.push(error.message);console.error('PAGE',error.message);});page.on('framenavigated',frame=>{if(frame===page.mainFrame())console.log('NAV '+frame.url());});
  const check=async(name,work)=>{console.log('START '+name+' '+page.url());await work();results.push({name,status:'passed'});console.log('PASS '+name);};
  const dialog=page.locator('#dashboard-confirm-modal'), confirm=page.locator('#confirm-btn');
  const close=async()=>{await page.keyboard.press('Escape');await dialog.waitFor({state:'detached'});};
  try {
    await page.goto('http://127.0.0.1:'+server.address().port+'/');
    await page.evaluate(()=>{CircuitModule.init();PluginModule.init();PolicyModule.init();NotificationModule.init();HealthCheckModule.init();LogsModule.init();});
    await check('Cancelling circuit, notification and log deletion sends no mutation',async()=>{
      for(const call of ['CircuitModule.resetAll()','NotificationModule.deleteChannel("channel")','NotificationModule.deleteRule("rule")','NotificationModule.clearHistory()','LogsModule.clearLogs()']) {
        const before=writes.length;await page.evaluate(call);await dialog.waitFor({state:'visible'});await close();assert.equal(writes.length,before,call);
      }
    });
    await check('Failed confirmation keeps error and retries once without duplicate writes',async()=>{
      failure=true;const before=writes.length;await page.evaluate(()=>CircuitModule.resetAll());await dialog.waitFor({state:'visible'});await confirm.click();await page.locator('#dashboard-confirm-modal [role=alert]').filter({hasText:'Fixture denied'}).waitFor();assert.equal(writes.length,before+1);assert.equal(await dialog.isVisible(),true);
      failure=false;slow=true;await confirm.click();assert.equal(await confirm.isDisabled(),true);await page.keyboard.press('Escape');assert.equal(await dialog.isVisible(),true);await dialog.waitFor({state:'detached'});slow=false;assert.equal(writes.length,before+2);
    });
    await check('Notifications use the selected IDs and confirmed history/log endpoint',async()=>{
      for(const [call,endpoint] of [['NotificationModule.deleteChannel("channel / 1")','/api/notifications/channels/channel%20%2F%201'],['NotificationModule.deleteRule("rule")','/api/notifications/rules/rule'],['NotificationModule.clearHistory()','/api/notifications/history'],['LogsModule.clearLogs()','/api/logs']]) {
        await page.evaluate(call);await dialog.waitFor({state:'visible'});await confirm.click();await dialog.waitFor({state:'detached'});assert.equal(writes.at(-1).path,endpoint);
      }
    });
    await check('View-only controls and API reject mutations before sending requests',async()=>{
      await page.evaluate(()=>{window.__dashboard.canEdit=false;DashboardLifecycle.applyCapabilities();});assert.equal(await page.locator('#mutate').isDisabled(),true);const before=writes.length;
      const status=await page.evaluate(async()=>{try{await DashboardApi.post('/api/mutation',{});}catch(error){return error.status;}});assert.equal(status,403);assert.equal(writes.length,before);await page.evaluate(()=>window.__dashboard.canEdit=true);
    });
    await check('403 preserves data and trace; retry clears only the error',async()=>{
      await page.evaluate(()=>CircuitModule.load());await page.locator('#circuit-content').evaluate(el=>el.dataset.result=el.innerHTML);
      failure=true;await page.evaluate(()=>CircuitModule.load());assert.equal(await page.locator('#circuit-content').evaluate(el=>el.dataset.result===el.innerHTML),true);assert.match(await page.locator('#circuit-content-request-status').innerText(),/fixture-trace/);
      failure=false;await page.evaluate(()=>CircuitModule.load());assert.equal(await page.locator('#circuit-content-request-status').count(),0);
    });
    await check('Statistics failures preserve values and last complete-success timestamp',async()=>{
      await page.evaluate(()=>StatsPageModule.init());await page.waitForFunction(()=>document.getElementById('stat-total-requests').textContent==='42');await page.evaluate(()=>StatsPageModule.loadAll());const time=await page.locator('#stats-last-updated').innerText();
      statsFailure=true;trafficFailure=true;await page.evaluate(()=>StatsPageModule.loadAll());assert.equal(await page.locator('#stat-total-requests').innerText(),'42');assert.equal(await page.locator('#stats-last-updated').innerText(),time);statsFailure=false;trafficFailure=false;
      await page.evaluate(()=>StatsPageModule.loadTrafficData());assert.equal(await page.locator('#qps-chart').count(),1);
    });
    await check('Latest read wins even when old fetch ignores cancellation; destroy blocks late rendering',async()=>{
      const result=await page.evaluate(async()=>{const scope=DashboardLifecycle.scope(),values=[];let resolve;const old=scope.read('same',()=>new Promise(r=>resolve=r),v=>values.push(v));await scope.read('same',async()=>2,v=>values.push(v));resolve(1);await old;let late;const pending=scope.read('late',()=>new Promise(r=>late=r),v=>values.push(v));scope.destroy();late(3);await pending;return values;});assert.deepEqual(result,[2]);
    });
    await check('Scheduled async refresh never overlaps and stops on disposal',async()=>{
      const result=await page.evaluate(async()=>{const scope=DashboardLifecycle.scope();let active=0,max=0,count=0;scope.every(async()=>{active++;max=Math.max(max,active);count++;await new Promise(r=>setTimeout(r,35));active--;},10);await new Promise(r=>setTimeout(r,120));scope.destroy();const before=count;await new Promise(r=>setTimeout(r,60));return {max,before,after:count};});assert.equal(result.max,1);assert.equal(result.before,result.after);
    });
    await check('Unknown runtime health stays unknown and configuration cannot inject markup',async()=>{
      await page.evaluate(()=>HealthCheckModule.renderHealthStatus([{clusterId:'cluster',destinationCount:1,healthCheck:{active:{enabled:true,path:'<img src=x onerror="window.injected=1">'}},runtime:[{active:'Unknown'}]}],[],document.getElementById('health-content')));
      assert.equal(await page.locator('#health-content img').count(),0);assert.equal(await page.locator('#health-content .stat-mini-value').nth(2).innerText(),'1');assert.equal(await page.evaluate(()=>window.injected),undefined);
    });
    await check('Persistence lookup failure remains unknown, rather than falsely disabled',async()=>{
      failure=true;await page.evaluate(()=>LogsModule.checkPersistenceStatus());assert.equal(await page.evaluate(()=>LogsModule.historySearch.persistenceEnabled),null);assert.equal(await page.locator('#log-history-entries .log-persistence-off').count(),0);failure=false;
    });
    await check('WAF, logging, AI, history and deployment initialize from repository controls',async()=>{
      await page.evaluate(async()=>{await Promise.all([DashboardWafSettings.init(),DashboardLogSettings.init(),AISettings.init(),HistoryModule.loadHistory(),DashboardDeployment.refresh()]);});
      assert.equal(await page.locator('#waf-enabled').isChecked(),true);assert.equal(await page.locator('#ai-temperature').inputValue(),'0');assert.equal(await page.locator('#ls-sampling-rate').inputValue(),'0');
    });
    for(const [name,call,id] of [
      ['Circuits','CircuitModule.load()','circuit-content'],['Plugins','PluginModule.load()','plugin-content'],['Policies','PolicyModule.load()','policy-content'],['Health','HealthCheckModule.loadHealthStatus()','health-content'],['Notifications history','NotificationModule.loadHistory()','notif-history-list'],['Notifications settings','NotificationModule.loadSettings()','notif-channels-list'],['WAF','DashboardWafSettings.init()','waf-settings-body'],['AI settings','AISettings.loadSettings()','ai-settings-form'],['AI analysis','AISettings.refreshAnalysis()','ai-analysis-list'],['History','HistoryModule.loadHistory()','history-content'],['Deployment','DashboardDeployment.refresh()','deployment-content']
    ]) await check(name+' rejects forbidden reads, preserves data and retries service failure',async()=>{
      await page.evaluate(call);const content=await page.locator('#'+id).innerHTML();failure=true;failureStatus=403;await page.evaluate(call);assert.equal(await page.locator('#'+id).innerHTML(),content);assert.match(await page.locator('#'+id+'-request-status').innerText(),/fixture-trace/);assert.equal(await page.locator('#'+id+'-request-status button').count(),0);
      failureStatus=503;await page.evaluate(call);assert.equal(await page.locator('#'+id+'-request-status button').count(),1);failure=false;await page.locator('#'+id+'-request-status button').click();await page.locator('#'+id+'-request-status').waitFor({state:'detached'});failureStatus=403;
    });
    await check('Logging and WAF keep failed drafts, lock pending writes and save sampling zero',async()=>{
      await page.locator('#ls-sampling-rate').evaluate(el=>{el.value='0';el.dispatchEvent(new Event('input',{bubbles:true}));});failure=true;await page.evaluate(()=>DashboardLogSettings.saveSettings());assert.equal(await page.locator('#ls-sampling-rate').inputValue(),'0');assert.equal(await page.locator('#ls-save-btn').isDisabled(),false);
      failure=false;slow=true;const before=writes.length;const pending=page.evaluate(()=>DashboardLogSettings.saveSettings());await page.waitForFunction(()=>document.getElementById('ls-save-btn').disabled);assert.equal(await page.locator('#ls-meta-retention').isDisabled(),true);await page.evaluate(()=>DashboardLogSettings.saveSettings());await pending;slow=false;assert.equal(writes.length,before+1);assert.equal(JSON.parse(writes.at(-1).body).logSamplingRate,0);
      await page.locator('#waf-whitelist').fill('127.0.0.1');failure=true;await page.evaluate(()=>DashboardWafSettings.save());assert.equal(await page.locator('#waf-whitelist').inputValue(),'127.0.0.1');failure=false;await page.evaluate(()=>DashboardWafSettings.save());assert.equal(JSON.parse(writes.at(-1).body).enableRequestSizeValidation,false);
    });
    await check('Read-only configuration cannot send WAF, logging or AI mutations',async()=>{
      const before=writes.length;await page.evaluate(async()=>{window.__dashboard.canEdit=false;DashboardLifecycle.applyCapabilities();await DashboardWafSettings.save();await DashboardLogSettings.saveSettings();await AISettings.save();await AISettings.testConnection();});assert.equal(writes.length,before);assert.equal(await page.locator('#ls-save-btn').isDisabled(),true);await page.evaluate(()=>window.__dashboard.canEdit=true);
    });
    await check('Hidden-document scheduling pauses until visible again',async()=>{
      const result=await page.evaluate(async()=>{const scope=DashboardLifecycle.scope();let calls=0;Object.defineProperty(document,'hidden',{configurable:true,get:()=>true});scope.every(()=>calls++,10);await new Promise(r=>setTimeout(r,50));const hiddenCalls=calls;delete document.hidden;await new Promise(r=>setTimeout(r,40));scope.destroy();return {hiddenCalls,visibleCalls:calls};});assert.equal(result.hiddenCalls,0);assert.ok(result.visibleCalls>0);
    });
    await check('Notification rows work with Enter/Space and escape hostile event and channel IDs',async()=>{
      const result=await page.evaluate(()=>{const id="channel');window.injected=1;//";NotificationModule.renderHistory({entries:[{id:'record" onclick="window.injected=1',timestamp:new Date().toISOString(),eventType:'<img src=x onerror="window.injected=1">',title:'Keyboard notification',message:'Details'}],total:1,page:1,pageSize:50});NotificationModule.renderChannels([{id,name:'Channel',type:'Webhook',url:'https://fixture.invalid',enabled:true}]);const original=NotificationModule.editChannel;let selected;NotificationModule.editChannel=value=>selected=value;document.querySelector('#notif-channels-list button[onclick*="editChannel"]').click();NotificationModule.editChannel=original;return {selected,id,images:document.querySelectorAll('#notif-history-list img').length,injected:window.injected,names:[...document.querySelectorAll('#notif-channels-list button')].map(b=>b.getAttribute('aria-label'))};});
      assert.equal(result.selected,result.id);assert.equal(result.images,0);assert.equal(result.injected,undefined);assert.ok(result.names.every(Boolean));const row=page.locator('#notif-history-list .notification-item');await row.focus();await page.keyboard.press('Enter');assert.equal(await row.getAttribute('aria-expanded'),'true');await page.keyboard.press('Space');assert.equal(await row.getAttribute('aria-expanded'),'false');
    });
    await check('HTTP 401 clears saved credentials and navigates to the configured login entry',async()=>{
      const authPage=await browser.newPage();try{await authPage.goto(page.url());await authPage.evaluate(()=>{DashboardApi.setToken('fixture-expired');window.__dashboard.loginUrl='/?expired=1';});failure=true;failureStatus=401;await Promise.all([authPage.waitForURL('**/?expired=1'),authPage.evaluate(()=>DashboardApi.get('/api/probe').catch(()=>{})).catch(()=>{})]);assert.equal(await authPage.evaluate(()=>localStorage.getItem('dashboard_token')),null);}finally{failure=false;failureStatus=403;await authPage.close();}
    });
    await check('Multipart upload preserves file data; timeout and loading completion remain distinct',async()=>{
      await page.evaluate(()=>DashboardApi.upload('/api/upload',new File(['Fixture file'],'fixture.txt')));assert.match(multipart,/multipart\/form-data; boundary=/);assert.match(multipart,/Fixture file/);
      const name=await page.evaluate(async()=>{try{await DashboardApi.request('/api/slow',{timeout:20});}catch(error){return error.name;}});assert.equal(name,'TimeoutError');
    });
    await check('Twenty thousand log records render a bounded virtual window',async()=>{
      const measure=await page.evaluate(()=>{
        DashboardState.set('filters.logs.maxCount',20000);DashboardState.set('filters.logs.gatewayOnly',false);
        DashboardState.set('data.logs',Array.from({length:20000},(_,index)=>({timestamp:new Date().toISOString(),level:'Information',eventType:'ProxyResponse',traceId:'trace-'+index,message:'Fixture log '+index,statusCode:200,routeId:'route',clusterId:'cluster'})));
        const start=performance.now();LogsModule.renderLogs();return {elapsedMs:performance.now()-start,records:LogsModule.virtualScroll.entries.length,domRows:document.querySelectorAll('#log-entries .log-item').length};
      });assert.equal(measure.records,20000);assert.ok(measure.domRows>0&&measure.domRows<100);results.push({name:'20000 log virtual rendering',...measure});
    });
    await check('Module disposal removes refresh events and aborts page reads',async()=>{
      const count=await page.evaluate(()=>{let calls=0;for(const name of ['CircuitModule','PluginModule','PolicyModule','HealthCheckModule']){window[name].destroy();window[name].load=()=>calls++;window[name].loadHealthStatus=()=>calls++;}document.dispatchEvent(new CustomEvent('dashboard:localeChange'));return calls;});assert.equal(count,0);
    });
    assert.deepEqual(errors,[]);
    fs.writeFileSync(path.join(output,'results.json'),JSON.stringify({evidence:'Edge with mocked HTTP',results,pageErrors:errors},null,2));
  } finally { await browser.close();await new Promise(resolve=>server.close(resolve)); }
})().catch(error=>{console.error(error);process.exitCode=1;});
