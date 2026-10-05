// Actual four login surfaces and shared password UI; all IAM HTTP is mocked.
const fs=require('node:fs'),path=require('node:path'),http=require('node:http'),assert=require('node:assert/strict');
const {chromium}=require('playwright');
const root=path.resolve(__dirname,'..'),host=path.join(root,'src/Industrial.Gateway.Host'),assets=path.join(root,'src/Aneiang.Yarp.Dashboard/wwwroot');
const output=process.env.CONSOLE_QA_OUTPUT||path.join(root,'docs/verification/2026-09-30');fs.mkdirSync(output,{recursive:true});
const read=relative=>fs.readFileSync(path.join(host,relative),'utf8');
const templates={console:require('./render-security-fixture.cjs')(root),sso:require('./render-sso-fixture.cjs')(root)};
for(const [key,name] of [['pda','PdaSecurityController'],['desktop','DesktopSecurityController']]) templates[key]=read('Controllers/'+name+'.cs').match(/var html = \$\$"""([\s\S]*?)""";/)[1].replace('{{authorizeJson}}',JSON.stringify('/connect/authorize?fixture='+key));
const prefix='/_content/Aneiang.Yarp.Dashboard/';
const allowed=new Set(['styles/console-tokens.css','styles/console-controls.css','styles/console-security.css','styles/console-deliveries.css','styles/console-sessions.css','js/console-sessions.js','styles/console-password.css','js/console-text.js','js/console-security.js','js/console-deliveries.js','js/console-password.js','styles/console-users.css','styles/console-registry.css','js/console-users.js','js/console-registry.js','js/console-operations.js','js/console-overview.js','js/console-account-flow.js','js/console-mfa.js']);
const server=http.createServer((req,res)=>{
 const key=req.url.split('?')[0].slice(1);if(templates[key]){res.setHeader('Content-Type','text/html; charset=utf-8');return res.end(templates[key]);}
 const relative=req.url.startsWith(prefix)?req.url.slice(prefix.length):'';if(!allowed.has(relative)){res.statusCode=404;return res.end();}
 res.setHeader('Content-Type',relative.endsWith('.css')?'text/css':'application/javascript');res.end(fs.readFileSync(path.join(assets,relative)));
});
const results=[],errors=[],posts=[];let failChange=false,slowChange=false,authorizeRequests=0,loginRequired=true;
const sleep=ms=>new Promise(resolve=>setTimeout(resolve,ms));
(async()=>{
 await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
 const browser=await chromium.launch({channel:process.env.CONSOLE_QA_BROWSER||'msedge',headless:true});
 const context=await browser.newContext({viewport:{width:1440,height:1000}});const page=await context.newPage();page.on('pageerror',error=>errors.push(error.message));
 await context.route('**/*',async route=>{
  const req=route.request(),url=new URL(req.url());
  if(url.pathname==='/reports/')return route.fulfill({body:'test reports destination'});
  if(url.pathname==='/connect/authorize'){authorizeRequests++;return route.fulfill({body:'test authorization'});}
  if(['/account/login','/platform/security/login'].includes(url.pathname))return route.fulfill({json:loginRequired?{authenticated:false,passwordChangeRequired:true,changeToken:'limited-proof',expiresIn:600}:{authenticated:true}});
  if(['/account/logout','/platform/security/logout'].includes(url.pathname))return route.fulfill({status:204});
  if(['/platform/security/change-password','/api/iam/me/password'].includes(url.pathname)){
   posts.push({path:url.pathname,body:req.postDataJSON(),authorization:req.headers().authorization});if(slowChange)await sleep(250);
   if(failChange){failChange=false;return route.fulfill({status:503,json:{error:'test failure'}});}
   return route.fulfill({json:{passwordChanged:true,requiresLogin:true}});
  }
  if(url.pathname==='/api/iam/capabilities')return route.fulfill({json:['IAM.Administration']});
  if(url.pathname==='/api/iam/v2/users')return route.fulfill({json:{items:[{id:'u',userName:'operator',displayName:'操作员',status:'Active',source:'Platform',enabled:true,mustChangePassword:true,permissionVersion:1}],total:1,page:1,pageSize:25}});
  if(url.pathname==='/api/iam/v2/users/u')return route.fulfill({json:{user:{id:'u',userName:'operator',displayName:'操作员',status:'Active',enabled:true,mustChangePassword:true},updatedAt:'2026-10-04T00:00:00Z'}});
  if(url.pathname.startsWith('/api/iam/'))return route.fulfill({json:[]});
  return route.continue();
 });
 const check=async(name,fn)=>{await fn();results.push({name,status:'passed'});console.log('PASS '+name);};
 const visit=async key=>{await page.goto('http://127.0.0.1:'+server.address().port+'/'+key);};
 const submitLogin=async key=>{
  await page.locator(key==='console'?'#iamUserName':'#userName').fill('operator');await page.locator(key==='console'?'#iamPassword':'#password').fill('temporary-password');
  await page.locator(key==='console'?'#iamLogin':'#loginForm button[type="submit"]').click();await page.locator('.credential-dialog[open]').waitFor();
 };
 const fill=async value=>{await page.locator('#credential-new').fill(value);await page.locator('#credential-confirm').fill(value);};
 try{
  for(const key of ['console','sso','pda','desktop']) await check(key+' 首次登录停留改密流程，不发授权请求或存储凭证',async()=>{
   await visit(key);await page.evaluate(()=>localStorage.clear());await submitLogin(key);
   assert.equal(authorizeRequests,0);assert.match(await page.locator('#credential-title').innerText(),/首次登录/);
   assert.equal(await page.evaluate(()=>JSON.stringify(localStorage).includes('limited-proof')),false);
   await page.getByRole('button',{name:'取消',exact:true}).click();await page.locator('.credential-dialog').waitFor({state:'detached'});
   assert.equal(posts.length,0);assert.match(await page.locator('#error').innerText(),/尚未完成首次改密/);
  });
  await visit('console');await submitLogin('console');
  await check('新密码长度和确认校验可访问，失败不请求服务端',async()=>{
   await fill('short');await page.getByRole('button',{name:'保存新密码'}).click();assert.equal(await page.locator('#credential-new').getAttribute('aria-invalid'),'true');
   await fill('different-password');await page.locator('#credential-confirm').fill('mismatch');await page.getByRole('button',{name:'保存新密码'}).click();
   assert.equal(await page.locator('#credential-confirm').getAttribute('aria-invalid'),'true');assert.equal(posts.length,0);
   await page.screenshot({path:path.join(output,'password-desktop.png'),fullPage:true});
  });
  await check('改密请求失败保留输入，双击仅提交一次并保留密码空格',async()=>{
   await fill(' new-password-with-spaces ');failChange=true;await page.getByRole('button',{name:'保存新密码'}).click();await page.locator('#credential-error').filter({hasText:'暂不可用'}).waitFor();
   assert.equal(await page.locator('#credential-new').inputValue(),' new-password-with-spaces ');const before=posts.length;slowChange=true;
   await page.getByRole('button',{name:'保存新密码'}).evaluate(button=>{button.click();button.click();});await page.keyboard.press('Escape');assert.equal(await page.locator('.credential-dialog').count(),1);
   await page.locator('.credential-dialog').waitFor({state:'detached'});slowChange=false;
   assert.equal(posts.length,before+1);assert.equal(posts.at(-1).body.newPassword,' new-password-with-spaces ');assert.equal(posts.at(-1).body.changeToken,'limited-proof');
   assert.equal(authorizeRequests,0);assert.match(await page.locator('#error').innerText(),/使用新密码重新登录/);
   assert.equal(await page.locator('#iamPassword').inputValue(),'');
  });
  await check('安全页显示待首次改密，重置提示说明临时密码和失效范围',async()=>{
   await page.evaluate(()=>localStorage.setItem('industrial_access_token','fresh-login-fixture'));await page.locator('#refresh').click();await page.getByText('Active · 待改密',{exact:true}).waitFor();await page.getByRole('button',{name:'查看详情',exact:true}).click();await page.getByRole('tab',{name:'账号恢复',exact:true}).click();await page.getByRole('button',{name:'重置临时密码',exact:true}).click();
   assert.match(await page.locator('#user-panel').innerText(),/重置密码使旧登录失效/);assert.equal(await page.getByLabel('临时密码（必填）').isVisible(),true);await page.locator('#formDialogCancel').click();await page.keyboard.press('Escape');
  });
  await check('自助改密要求当前密码并使用 Bearer，成功清除本机令牌',async()=>{
   await page.evaluate(()=>localStorage.setItem('industrial_access_token','fixture-access'));await page.getByRole('button',{name:'修改我的密码'}).click();
   await fill('new-own-password');await page.getByRole('button',{name:'保存新密码'}).click();assert.equal(await page.locator('#credential-current').getAttribute('aria-invalid'),'true');
   await page.locator('#credential-current').fill(' current-with-spaces ');await page.getByRole('button',{name:'保存新密码'}).click();await page.locator('.credential-dialog').waitFor({state:'detached'});
   assert.equal(posts.at(-1).path,'/api/iam/me/password');assert.equal(posts.at(-1).body.currentPassword,' current-with-spaces ');assert.equal(posts.at(-1).authorization,'Bearer fixture-access');
   assert.equal(await page.evaluate(()=>localStorage.getItem('industrial_access_token')),null);await page.locator('#error').filter({hasText:'使用新密码重新登录'}).waitFor();
  });
  await check('手机改密不溢出、焦点在弹窗内，Escape 取消且焦点恢复',async()=>{
   await page.setViewportSize({width:390,height:844});await visit('sso');await submitLogin('sso');
   assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
   assert.equal(await page.evaluate(()=>document.querySelector('.credential-dialog').contains(document.activeElement)),true);
   await page.screenshot({path:path.join(output,'password-mobile.png')});const before=posts.length;await page.keyboard.press('Escape');await page.locator('.credential-dialog').waitFor({state:'detached'});
   assert.equal(posts.length,before);assert.equal(await page.locator('#submit').isEnabled(),true);
  });
  await check('正常登录响应仍执行原返回地址',async()=>{
   loginRequired=false;await page.locator('#password').fill('new-password');await page.locator('#submit').click();await page.waitForURL('**/reports/');
  });
  assert.deepEqual(errors,[]);fs.writeFileSync(path.join(output,'password-ui-results.json'),JSON.stringify({kind:'real-login-UI-mocked-IAM',passed:results.length,results,errors},null,2));
 }catch(error){await page.screenshot({path:path.join(output,'password-failure.png'),fullPage:true});console.log('PAGE ERRORS',errors);throw error;}
 finally{await browser.close();server.close();}
})().catch(error=>{console.error(error);server.close();process.exitCode=1;});
