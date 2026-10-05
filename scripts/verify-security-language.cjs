// English copy, keyboard, accessibility, large permission sets and native browser zoom in an isolated Edge profile.
const fs=require('node:fs'),path=require('node:path'),http=require('node:http'),assert=require('node:assert/strict');
const {chromium}=require('playwright');
const root=path.resolve(__dirname,'..'),assets=path.join(root,'src/Aneiang.Yarp.Dashboard/wwwroot');
const output=process.env.CONSOLE_QA_OUTPUT||path.join(root,'docs/verification/2026-10-05/security-language');fs.mkdirSync(output,{recursive:true});
const axe=process.env.CONSOLE_QA_AXE_PATH||require.resolve('axe-core/axe.min.js');
const html=require('./render-security-fixture.cjs')(root,'en-US').replace('<h1>控制台</h1>','<h1>Console</h1>').replace('lang="zh-CN"','lang="en-US"');
const resources=Array.from({length:2000},(_,index)=>({systemCode:'MES',code:'MES.Permission.'+index,name:'Machine permission '+index,type:'Api',enabled:true}));
const user={id:'user-1',userName:'operator',displayName:'Operator',source:'Platform',status:'Active',tenant:'factory',enabled:true,permissionVersion:1};
const role={id:'reader',scopeType:'Platform',code:'READER',name:'Reader',enabled:true};
const system={code:'MES',name:'Manufacturing',enabled:true,resourceVersion:'v1',manifestHash:'fixture-hash',updatedAt:'2026-10-05T00:00:00Z'};
const paged=items=>({items,total:items.length,page:1,pageSize:25});
const server=http.createServer((req,res)=>{const url=new URL(req.url,'http://localhost');if(url.pathname==='/fixture'){res.setHeader('Content-Type','text/html; charset=utf-8');return res.end(html);}const prefix='/_content/Aneiang.Yarp.Dashboard/';const file=path.resolve(assets,decodeURIComponent(url.pathname).slice(prefix.length));if(!url.pathname.startsWith(prefix)||!file.startsWith(assets+path.sep)||!fs.existsSync(file)){res.statusCode=404;return res.end();}res.setHeader('Content-Type',file.endsWith('.css')?'text/css':'application/javascript');res.end(fs.readFileSync(file));});
(async()=>{
 await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
 const profile=path.join(output,'edge-profile-'+Date.now()),context=await chromium.launchPersistentContext(profile,{channel:'msedge',headless:true,viewport:null,args:['--window-size=1440,1000']}),page=context.pages()[0],results=[],errors=[],audits=[],zoomResults=[];
 page.on('pageerror',error=>errors.push(error.message));await context.addInitScript(()=>localStorage.setItem('industrial_access_token','fixture-token'));
 await context.route('**/api/iam/**',route=>{
  const endpoint=new URL(route.request().url()).pathname.slice('/api/iam'.length).replace(/\/$/,'');
  const replies={'/capabilities':['IAM.Administration'],'/v2/users':paged([user]),'/v2/users/user-1':{user,updatedAt:system.updatedAt},'/v2/roles':paged([role]),'/resources':resources,'/systems':[system],'/registry/systems':paged([system]),'/registry/applications':paged([]),'/registry/clients':paged([]),'/registry/clients/reconciliation':paged([]),'/v2/resources':paged(resources.slice(0,25)),'/identity-links':paged([]),'/v2/audit':paged([]),'/me/sessions':{...paged([]),currentSessionId:'current'},'/permission-deliveries':{...paged([]),summary:{pending:0,failed:0,succeeded:0}},'/v2/roles/reader/permissions':['MES.Permission.1'],'/operations/diagnostics':{auditCount:0,activeSessions:1,requireAdministratorMfa:false,accountMailConfigured:false,auditRetentionDays:365,sessionRetentionDays:90,accountDeliveries:[]},'/v2/overview':{users:1,roles:1,systems:1,clients:0,disabledUsers:0,lockedUsers:0,activeSessions:1,permissionChanges24h:0,windowStart:'2026-10-04T00:00:00Z',capturedAt:'2026-10-05T00:00:00Z',recentChanges:[]}};
  if(!(endpoint in replies))console.log('UNHANDLED '+endpoint);
  return route.fulfill({json:replies[endpoint]??[]});
 });
 const check=async(name,work)=>{await work();results.push({name,status:'passed'});console.log('PASS '+name);};
 const navigate=async view=>{await page.locator('[data-view="'+view+'"]').click();await page.waitForFunction(()=>document.getElementById('content').getAttribute('aria-busy')==='false');assert.equal(await page.locator('#error').innerText(),'');};
 try{
  await page.goto('http://127.0.0.1:'+server.address().port+'/fixture');await page.locator('#user-create').waitFor();
  await check('English security navigation and all thirteen sections have no untranslated Chinese UI',async()=>{
   for(const view of ['users','overview','roles','systems','applications','resources','clients','reconciliation','migrations','audit','sessions','deliveries','operations']){
    console.log('VIEW '+view);await navigate(view);const text=await page.locator('body').innerText();assert.doesNotMatch(text,/[\u3400-\u9fff]/,view);
    await page.addScriptTag({path:axe});const audit=await page.evaluate(()=>axe.run(document.body,{runOnly:{type:'tag',values:['wcag2a','wcag2aa']}}));audits.push({view,violations:audit.violations});
   }
  });
  await check('Large permission catalog keeps hidden selections and filters by keyboard',async()=>{
   await navigate('roles');const start=Date.now();await page.getByRole('button',{name:'Permissions',exact:true}).click();await page.locator('#permissionBody input[type=checkbox]').first().waitFor();
   const elapsedMs=Date.now()-start;await page.locator('#permissionSearch').fill('1999');await page.waitForTimeout(300);assert.equal(await page.locator('#permissionBody input[data-permission-code^="MES.Permission"]:visible').count(),1);
   await page.locator('#permissionSearch').fill('');await page.waitForTimeout(300);assert.equal(await page.locator('#permissionBody input[data-permission-code="MES.Permission.1"]').isChecked(),true);
   await page.keyboard.press('Escape');assert.equal(await page.locator('#permissionDialog').isVisible(),false);results.push({name:'2000 permission render',elapsedMs,records:resources.length});
  });
  await check('Native Edge zoom 125%, 150% and 200% changes CSS viewport without pinch or device emulation',async()=>{
   for(const zoom of [1.25,1.5,2]){
    await page.goto('edge://settings/appearance');const actual=await page.evaluate(async value=>{await chrome.settingsPrivate.setDefaultZoom(value);return await chrome.settingsPrivate.getDefaultZoom();},zoom);assert.equal(actual,zoom);
    await page.goto('http://127.0.0.1:'+server.address().port+'/fixture');await page.locator('#user-create').waitFor();
    const dimensions=await page.evaluate(()=>({innerWidth,outerWidth,dpr:devicePixelRatio,pinchScale:visualViewport.scale,scrollWidth:document.documentElement.scrollWidth}));assert.ok(Math.abs(dimensions.dpr-zoom)<.01);assert.equal(dimensions.pinchScale,1);assert.ok(dimensions.scrollWidth<=dimensions.innerWidth+1,JSON.stringify(dimensions));
    const session=await context.newCDPSession(page);const screenshot=await session.send('Page.captureScreenshot',{format:'png',captureBeyondViewport:false});await session.detach();const pixels=Buffer.from(screenshot.data,'base64');fs.writeFileSync(path.join(output,'security-zoom-'+zoom+'.png'),pixels);zoomResults.push({zoom,nativeSetting:actual,...dimensions,screenshotWidth:pixels.readUInt32BE(16),screenshotHeight:pixels.readUInt32BE(20)});
   }
  });
  fs.writeFileSync(path.join(output,'accessibility.json'),JSON.stringify(audits,null,2));
  assert.deepEqual(audits.flatMap(x=>x.violations.map(v=>({view:x.view,id:v.id,nodes:v.nodes.map(n=>n.target)}))),[]);
  assert.deepEqual(errors,[]);fs.writeFileSync(path.join(output,'results.json'),JSON.stringify({evidence:'Edge with mocked IAM HTTP',results,zoomResults,pageErrors:errors},null,2));
 }catch(error){fs.writeFileSync(path.join(output,'failure.json'),JSON.stringify({message:error.message,errors,audits,results,zoomResults},null,2));await page.screenshot({path:path.join(output,'failure.png'),fullPage:true});throw error;}
 finally{await context.close();await new Promise(resolve=>server.close(resolve));}
})().catch(error=>{console.error(error);process.exitCode=1;});
