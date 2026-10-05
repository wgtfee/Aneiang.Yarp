// Isolated browser regression: real page assets, mocked IAM HTTP. No live accounts or systems.
const fs = require('node:fs');
const path = require('node:path');
const http = require('node:http');
const assert = require('node:assert/strict');
const { chromium } = require('playwright');
const root = path.resolve(__dirname, '..');
const source = path.join(root, 'src/Industrial.Gateway.Host/Views/Platform/Security.cshtml');
const assets = path.join(root, 'src/Aneiang.Yarp.Dashboard/wwwroot');
const output = process.env.CONSOLE_QA_OUTPUT || path.join(root, 'docs/verification/2026-09-29');
fs.mkdirSync(output, { recursive: true });
const pageHtml = require('./render-security-fixture.cjs')(root);
const resources = [
  { systemCode:'MES',code:'MES.A',name:'查看设备',type:'Api',enabled:true },
  { systemCode:'MES',code:'MES.B',name:'编辑设备',type:'Api',enabled:true },
  {systemCode:'MES',code:'MES.Old',name:'旧设备授权',type:'Api',enabled:true,deprecated:true}
];
const users = [{id:'user-1',userName:'operator',displayName:'现场操作员',source:'Platform',status:'Active',tenant:'factory-a',enabled:true,permissionVersion:1}];
const roles = [{id:'READER',scopeType:'Platform',code:'READER',name:'只读角色',enabled:true},{id:'ADMIN',scopeType:'Platform',code:'ADMIN',name:'管理员',enabled:true}];
let roleSelection=['MES.A'],failRoleSave=false;
const mutations = [];
const results = [];
let failCreate = true, denyRoles = false, failPermissions = false, slowUsers = false, delayCreate = false;
const server = http.createServer((req, res) => {
  if (req.url === '/fixture') { res.setHeader('Content-Type','text/html; charset=utf-8'); return res.end(pageHtml); }
  const prefix='/_content/Aneiang.Yarp.Dashboard/';
  const allowed = ['styles/console-sessions.css','js/console-sessions.js','styles/console-password.css','js/console-password.js','styles/console-tokens.css','styles/console-controls.css','styles/console-security.css','styles/console-deliveries.css','js/console-deliveries.js','js/console-text.js','js/console-security.js','styles/console-users.css','styles/console-registry.css','js/console-users.js','js/console-registry.js','js/console-operations.js','js/console-overview.js','js/console-account-flow.js','js/console-mfa.js'];
  const relative = req.url?.startsWith(prefix) ? req.url.slice(prefix.length) : '';
  if (!allowed.includes(relative)) { res.statusCode=404; return res.end(); }
  res.setHeader('Content-Type',relative.endsWith('.css')?'text/css':'application/javascript');
  res.end(fs.readFileSync(path.join(assets,relative)));
});
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
(async () => {
  await new Promise(resolve => server.listen(0,'127.0.0.1',resolve));
  const browser = await chromium.launch({channel:process.env.CONSOLE_QA_BROWSER || 'msedge',headless:true});
  const page = await browser.newPage({viewport:{width:1440,height:1000}});
  const errors=[]; page.on('pageerror',error=>errors.push(error.message));
  await page.addInitScript(()=>localStorage.setItem('industrial_access_token','isolated-fixture-token'));
  await page.route('**/api/iam/**',async route=>{
    const request=route.request(), endpoint=new URL(request.url()).pathname.slice('/api/iam'.length);
    if(request.method()!=='GET'){
      mutations.push({endpoint,method:request.method(),body:request.postDataJSON()});
      if(endpoint==='/users'){
        if(delayCreate) await sleep(250);
        if(failCreate)return route.fulfill({status:409,json:{error:'用户名已存在'}});
        users.push({id:'user-2',...request.postDataJSON(),enabled:true,permissionVersion:1});
        return route.fulfill({status:201,json:users.at(-1)});
      }
      if(endpoint==='/v2/roles/READER/permissions'){await sleep(200);if(failRoleSave)return route.fulfill({status:503,json:{error:'fixture permissions unavailable'}});roleSelection=request.postDataJSON().permissionCodes;}
      return route.fulfill({status:204});
    }
    if(endpoint==='/capabilities')return route.fulfill({json:['IAM.Administration']});
    if(endpoint==='/v2/users'){if(slowUsers)await sleep(300);return route.fulfill({json:{items:users,total:users.length,page:1,pageSize:25}});}
    if(endpoint==='/v2/users/user-1')return route.fulfill({json:{user:users[0],updatedAt:'2026-10-04T00:00:00Z'}});
    if(endpoint==='/v2/roles')return denyRoles?route.fulfill({status:403,json:{error:'无权查看角色'}}):route.fulfill({json:{items:roles,total:roles.length,page:1,pageSize:25}});
    if(endpoint==='/v2/users/user-1/roles')return route.fulfill({json:['READER']});
    if(endpoint==='/resources')return failPermissions?route.fulfill({status:503,json:{error:'fixture outage'}}):route.fulfill({json:resources});
    if(endpoint==='/v2/roles/READER/permissions')return route.fulfill({json:roleSelection});
    if(endpoint==='/systems')return route.fulfill({json:[{code:'MES',name:'生产系统',enabled:true,resourceVersion:'v3',manifestHash:'fixture-manifest-hash',updatedAt:'2026-10-05T01:00:00Z'}]});
    if(endpoint==='/v2/resources')return route.fulfill({json:{items:resources.map(item=>({...item,version:'v3',apiPath:'/api/device',httpMethod:'GET',parentCode:'MES.Menu'})),total:resources.length,page:1,pageSize:25}});
    if(endpoint==='/registry/systems')return route.fulfill({json:{items:[{code:'MES',name:'生产系统',enabled:true}],total:1,page:1,pageSize:100}});
    if(endpoint==='/users/user-1/system-access')return route.fulfill({json:[]});
    return route.fulfill({json:[]});
  });
  const check=async(name,fn)=>{await fn();results.push({name,status:'passed'});console.log('PASS '+name);};
  try{
    await page.goto('http://127.0.0.1:'+server.address().port+'/fixture');
    await page.getByRole('button',{name:'新增用户',exact:true}).waitFor();
    await check('共享控件尺寸与初始数据',async()=>{
      assert.equal(await page.getByRole('button',{name:'新增用户',exact:true}).evaluate(el=>el.getBoundingClientRect().height),38);
      assert.equal(await page.locator('#content tbody tr').count(),1);
      assert.equal(await page.getByRole('button',{name:'查看详情',exact:true}).first().evaluate(el=>el.getBoundingClientRect().height),30);
      assert.equal(await page.locator('#authNotice').isVisible(),false);
      await page.screenshot({path:path.join(output,'security-desktop.png'),fullPage:true});
    });
    await check('角色绑定使用稳定 ID，取消不写入',async()=>{
      await page.getByRole('button',{name:'查看详情',exact:true}).first().click();
      await page.getByRole('tab',{name:'角色',exact:true}).click();
      await page.locator('#user-roles input[value="READER"]').waitFor();
      assert.equal(await page.locator('#user-roles input[value="READER"]').isChecked(),true);
      await page.keyboard.press('Escape');
      assert.equal(mutations.length,0);
      assert.equal(await page.evaluate(()=>document.activeElement.textContent),'查看详情');
    });
    await check('锁定与系统准入取消均无副作用',async()=>{
      await page.getByRole('button',{name:'查看详情',exact:true}).first().click();
      await page.getByRole('button',{name:'锁定 / 解锁',exact:true}).click();
      await page.locator('#fld_locked').selectOption('false');await page.locator('#formDialogCancel').click();
      await page.getByRole('tab',{name:'系统准入',exact:true}).click();
      await page.getByRole('button',{name:'授予准入',exact:true}).click();await page.locator('#confirmDialogCancel').click();
      await page.keyboard.press('Escape');assert.equal(mutations.length,0);
    });
    await check('失败保留输入、密码空格保留、防重复提交、成功关闭',async()=>{
      await page.getByRole('button',{name:'新增用户',exact:true}).click();
      await page.locator('#fld_userName').fill('new-operator');
      await page.locator('#fld_password').fill(' 12345678 ');
      delayCreate=true;
      await page.locator('#formDialogOk').click();
      assert.equal(await page.locator('#formDialogOk').isDisabled(),true);
      await page.locator('#formDialogError').filter({hasText:'用户名已存在'}).waitFor();
      assert.equal(await page.locator('#formDialog').evaluate(el=>el.open),true);
      assert.equal(await page.locator('#fld_userName').inputValue(),'new-operator');
      assert.equal(mutations.at(-1).body.password,' 12345678 ');
      assert.equal(mutations.filter(item=>item.endpoint==='/users').length,1);
      await page.screenshot({path:path.join(output,'security-form-error.png'),fullPage:true});
      failCreate=false;
      await page.locator('#formDialogOk').click();
      await page.locator('#formDialog').waitFor({state:'hidden'});
      assert.equal(await page.locator('#content tbody tr').count(),2);
    });
    await check('权限筛选后保存保留隐藏选择',async()=>{
      await page.locator('[data-view="roles"]').click();
      await page.getByRole('button',{name:'权限配置',exact:true}).first().click();
      await page.locator('[data-permission-code="MES.A"]').waitFor();
      await page.locator('#permissionSearch').fill('MES.B');
      await page.locator('[data-permission-code="MES.B"]').check();
      await page.locator('#permissionSearch').fill('MES.A');
      await page.locator('#permissionSave').click();
      await page.locator('#confirmDialogMessage').filter({hasText:'MES.B'}).waitFor();await page.locator('#confirmDialogOk').click();
      await page.locator('#permissionDialog').waitFor({state:'hidden'});
      assert.deepEqual(mutations.at(-1).body.permissionCodes.sort(),['MES.A','MES.B']);
    });
    await check('历史失效授权可见、保存保留、明确移除与失败重试',async()=>{
      roleSelection=['MES.A','MES.Old'];await page.getByRole('button',{name:'权限配置',exact:true}).first().click();
      await page.locator('[data-remove-history="MES.Old"]').waitFor();
      assert.equal(await page.locator('[data-permission-code="MES.Old"]').count(),0);
      assert.equal(await page.locator('#permissionDialog').evaluate(el=>el.classList.contains('permission-side-panel')),true);
      await page.locator('[data-permission-code="MES.B"]').check();
      await page.locator('#permissionSave').click();await page.locator('#confirmDialogOk').click();await page.locator('#permissionDialog').waitFor({state:'hidden'});
      assert.deepEqual(mutations.at(-1).body.permissionCodes.sort(),['MES.A','MES.B','MES.Old']);
      await page.getByRole('button',{name:'权限配置',exact:true}).first().click();await page.locator('[data-remove-history="MES.Old"]').click();
      await page.locator('#permissionSelected').check();await page.locator('#permissionSystem').selectOption('MES');
      await page.locator('#permissionSave').click();assert.match(await page.locator('#confirmDialogMessage').innerText(),/移除：MES.Old/);
      failRoleSave=true;await page.locator('#confirmDialogOk').click();assert.equal(await page.locator('#permissionSearch').isDisabled(),true);
      await page.locator('#confirmDialogError').filter({hasText:'请求失败'}).waitFor();await page.locator('#confirmDialogCancel').click();
      assert.equal(await page.locator('[data-remove-history="MES.Old"]').isDisabled(),true);
      failRoleSave=false;await page.locator('#permissionSave').click();await page.locator('#confirmDialogOk').click();await page.locator('#permissionDialog').waitFor({state:'hidden'});
      assert.deepEqual(mutations.at(-1).body.permissionCodes.sort(),['MES.A','MES.B']);
    });
    await check('桌面权限侧栏切换角色和离页均保护草稿，手机保持焦点限制',async()=>{
      await page.getByRole('button',{name:'权限配置',exact:true}).first().click();await page.locator('[data-permission-code="MES.A"]').waitFor();await page.screenshot({path:path.join(output,'role-permissions-desktop.png'),fullPage:true});await page.locator('[data-permission-code="MES.A"]').uncheck();
      await page.locator('[data-view="resources"]').click();await page.locator('#confirmDialogCancel').click();assert.equal(await page.locator('#title').innerText(),'角色管理');
      await page.getByRole('button',{name:'权限配置',exact:true}).last().click();await page.locator('#confirmDialogCancel').click();assert.match(await page.locator('#permissionTitle').innerText(),/只读角色/);
      await page.setViewportSize({width:390,height:844});await page.waitForFunction(()=>document.getElementById('permissionDialog').matches(':modal'));for(let i=0;i<12;i++)await page.keyboard.press('Tab');assert.equal(await page.evaluate(()=>document.getElementById('permissionDialog').contains(document.activeElement)),true);
      await page.screenshot({path:path.join(output,'role-permissions-mobile.png'),fullPage:true});
      await page.keyboard.press('Escape');await page.locator('#confirmDialogOk').click();await page.locator('#permissionDialog').waitFor({state:'hidden'});await page.setViewportSize({width:1440,height:1000});
    });
    await check('资源目录显示系统 Manifest 与 API、Method、父资源、版本和废弃状态',async()=>{
      await page.locator('[data-view="resources"]').click();await page.locator('[data-resource-system="MES"]').click();await page.locator('.resource-manifest').waitFor();
      assert.match(await page.locator('.resource-manifest').innerText(),/fixture-manifest-hash/);assert.match(await page.locator('#content').innerText(),/GET/);assert.match(await page.locator('#content').innerText(),/已废弃/);
      await page.screenshot({path:path.join(output,'resource-catalog-desktop.png'),fullPage:true});await page.setViewportSize({width:390,height:844});assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),true);await page.setViewportSize({width:1440,height:1000});await page.locator('[data-view="roles"]').click();
    });
    await check('权限加载失败禁止保存空授权',async()=>{
      failPermissions=true;
      await page.getByRole('button',{name:'权限配置',exact:true}).first().click();
      await page.locator('#permissionBody').filter({hasText:'无法加载权限资源'}).waitFor();
      assert.equal(await page.locator('#permissionSave').isDisabled(),true);
      await page.keyboard.press('Escape');
      failPermissions=false;
    });
    await check('403 显示权限错误，不显示登录过期',async()=>{
      denyRoles=true;
      await page.locator('#refresh').click();
      await page.locator('#error').filter({hasText:'当前账号没有此操作权限'}).waitFor();
      assert.equal(await page.locator('#authNotice').isVisible(),false);
      denyRoles=false;
    });
    await check('切换页面后旧响应不会覆盖新页面',async()=>{
      slowUsers=true;
      await page.locator('[data-view="users"]').click();
      await page.locator('[data-view="roles"]').click();
      await page.getByRole('button',{name:'新增角色',exact:true}).waitFor();
      await sleep(450);
      assert.equal(await page.locator('#title').innerText(),'角色管理');
      assert.equal(await page.getByRole('button',{name:'新增用户',exact:true}).count(),0);
      slowUsers=false;
    });
    await check('移动端弹窗、焦点限制与 Escape',async()=>{
      await page.setViewportSize({width:390,height:844});
      await page.locator('[data-view="users"]').click();
      await page.getByRole('button',{name:'新增用户',exact:true}).click();
      assert.equal(await page.locator('#formDialog').evaluate(el=>el.getBoundingClientRect().right<=innerWidth),true);
      for(let i=0;i<9;i++)await page.keyboard.press('Tab');
      assert.equal(await page.evaluate(()=>document.getElementById('formDialog').contains(document.activeElement)),true);
      await page.screenshot({path:path.join(output,'security-mobile-dialog.png'),fullPage:true});
      await page.keyboard.press('Escape');
      assert.equal(await page.locator('#formDialog').evaluate(el=>el.open),false);
    });
    await check('角色编码特殊字符不会变成页面脚本',async()=>{
      const special="operator');window.__injected=1;//";
      roles.push({id:special,scopeType:'Platform',code:special,name:'特殊编码角色',enabled:true});
      await page.locator('[data-view="roles"]').click();
      await page.getByRole('button',{name:'权限配置',exact:true}).last().click();
      await page.locator('#permissionDialog[open]').waitFor();
      assert.equal(await page.locator('#permissionTitle').innerText(),'角色权限：特殊编码角色');
      assert.equal(await page.evaluate(()=>window.__injected),undefined);
      await page.keyboard.press('Escape');
    });

    assert.deepEqual(errors,[]);
    fs.writeFileSync(path.join(output,'console-ui-results.json'),JSON.stringify({kind:'isolated-browser-with-mocked-IAM',results,pageErrors:errors},null,2));
  }finally{await browser.close();await new Promise(resolve=>server.close(resolve));}
})().catch(error=>{console.error(error);server.close();process.exitCode=1;});
