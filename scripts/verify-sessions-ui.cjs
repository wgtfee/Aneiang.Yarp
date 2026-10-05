// Actual security page and assets; session HTTP responses are controlled test doubles.
const fs=require('node:fs'),path=require('node:path'),http=require('node:http'),assert=require('node:assert/strict');
const {chromium}=require('playwright');
const root=path.resolve(__dirname,'..'),assets=path.join(root,'src/Aneiang.Yarp.Dashboard/wwwroot');
const output=process.env.CONSOLE_QA_OUTPUT||path.join(root,'docs/verification/2026-09-30');fs.mkdirSync(output,{recursive:true});
const html=require('./render-security-fixture.cjs')(root);
const prefix='/_content/Aneiang.Yarp.Dashboard/';
const allowed=new Set(['styles/console-sessions.css','js/console-sessions.js','styles/console-password.css','js/console-password.js','styles/console-tokens.css','styles/console-controls.css','styles/console-security.css','styles/console-deliveries.css','js/console-text.js','js/console-security.js','js/console-deliveries.js','styles/console-users.css','styles/console-registry.css','js/console-users.js','js/console-registry.js','js/console-operations.js','js/console-overview.js','js/console-account-flow.js','js/console-mfa.js']);
const server=http.createServer((req,res)=>{
 if(req.url==='/fixture'){res.setHeader('Content-Type','text/html; charset=utf-8');return res.end(html);}
 const relative=req.url.startsWith(prefix)?req.url.slice(prefix.length):'';
 if(!allowed.has(relative)){res.statusCode=404;return res.end();}
 res.setHeader('Content-Type',relative.endsWith('.css')?'text/css':'application/javascript');res.end(fs.readFileSync(path.join(assets,relative)));
});
const sleep=ms=>new Promise(resolve=>setTimeout(resolve,ms));
const rows=Array.from({length:23},(_,i)=>({id:(i+1).toString(16).padStart(32,'0'),userId:'user-a',userAgent:i===1?'<img src=x onerror=alert(1)>':('Windows browser '+i),
 status:i===22?'Expired':'Active',createdAt:'2026-09-30T01:00:00Z',expiresAt:'2026-10-07T01:00:00Z',revokedAt:null,revokedBy:null,revokeReason:null,
 isCurrent:i===0,canRevoke:i!==22,clients:i===0?[{clientId:'industrial-gateway-web',lastAuthorizedAt:'2026-09-30T01:01:00Z'}]:[]}));
const posts=[],queries=[],results=[];let deny=false,readOnly=false,slow=false,failPost=false,slowPost=false,failQuery=false,force401=false;
(async()=>{
 await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
 const browser=await chromium.launch({channel:process.env.CONSOLE_QA_BROWSER||'msedge',headless:true});
 const page=await browser.newPage({viewport:{width:1440,height:1000}});const errors=[];page.on('pageerror',e=>errors.push(e.message));
 await page.addInitScript(()=>localStorage.setItem('industrial_access_token','isolated-session-token'));
 await page.route('**/platform/security/logout',route=>route.fulfill({status:204}));
 await page.route('**/api/iam/**',async route=>{
  const req=route.request(),url=new URL(req.url()),endpoint=url.pathname.slice('/api/iam'.length);
  if(endpoint==='/capabilities')return route.fulfill({json:['IAM.Administration']});
  if(endpoint==='/v2/users')return route.fulfill({json:{items:[{id:'user-a',userName:'operator',displayName:'操作员',enabled:true}],total:1,page:1,pageSize:25}});
  if(endpoint==='/users')return route.fulfill({json:[{id:'user-a',userName:'operator',displayName:'操作员',enabled:true,permissionVersion:7}]});
  if(/\/sessions$/.test(endpoint)){
   queries.push(endpoint+url.search);if(slow)await sleep(350);
   if(force401)return route.fulfill({status:401,json:{error:'登录会话已失效'}});
   if(deny)return route.fulfill({status:403,json:{error:'需要查看用户会话权限。'}});
   if(failQuery)return route.fulfill({status:503,json:{error:'test outage'}});
   const n=Number(url.searchParams.get('page')||1),size=Number(url.searchParams.get('pageSize')||20),items=endpoint.includes('/missing/')?[]:rows;
   return route.fulfill({json:{items:items.slice((n-1)*size,n*size).map(x=>({...x,canRevoke:x.canRevoke&&!readOnly})),total:items.length,page:n,pageSize:size,canRevokeAll:!readOnly,userId:'user-a'}});
  }
  if(/\/sessions\/(revoke-all|[^/]+\/revoke)$/.test(endpoint)){
   const body=req.postDataJSON();posts.push({endpoint,body});if(slowPost)await sleep(350);
   if(failPost){failPost=false;return route.fulfill({status:503,json:{error:'test failure'}});}
   const all=endpoint.endsWith('/revoke-all'),row=rows.find(x=>endpoint.endsWith('/'+x.id+'/revoke'));
   if(row){row.status='Revoked';row.canRevoke=false;row.revokeReason=body.reason;row.revokedAt='2026-09-30T02:00:00Z';row.revokedBy='user-a';}
   return route.fulfill({json:{revokedCount:all?rows.length:1,alreadyRevoked:false,currentSessionRevoked:all?false:row?.isCurrent}});
  }
  return route.fulfill({json:[]});
 });
 const ready=()=>page.locator('#session-panel').waitFor();
 const open=async()=>{await page.locator('[data-view="sessions"]').click();await ready();};
 const query=async value=>{await page.locator('#session-user').fill(value);await page.getByRole('button',{name:'查询',exact:true}).click();};
 const check=async(name,fn)=>{await fn();results.push({name,status:'passed'});console.log('PASS '+name);};
 try{
  await page.goto('http://127.0.0.1:'+server.address().port+'/fixture');await page.getByRole('button',{name:'新增用户',exact:true}).waitFor();await open();
  await check('默认我的会话、当前标识、关联应用与文本转义',async()=>{
   assert.equal(await page.locator('.session-table tbody tr').count(),20);assert.match(queries.at(-1),/^\/me\/sessions/);
   assert.equal(await page.getByText('当前会话',{exact:true}).count(),1);assert.match(await page.locator('.session-table').innerText(),/industrial-gateway-web/);
   assert.equal(await page.locator('.session-table img').count(),0);assert.match(await page.locator('.session-table').innerText(),/<img src=x/);
   await page.screenshot({path:path.join(output,'sessions-desktop.png'),fullPage:true});
  });
  await check('分页与过期记录不显示撤销按钮',async()=>{
   await page.locator('#session-next').click();await ready();assert.equal(await page.locator('.session-table tbody tr').count(),3);
   assert.equal(await page.locator('.session-table tbody tr').last().getByRole('button').count(),0);assert.equal(await page.locator('#session-next').isDisabled(),true);
   await page.locator('#session-prev').click();await ready();
  });
  await check('撤销必填原因、取消与 Escape 不写入',async()=>{
   await page.locator('[data-session-revoke]').nth(1).click();await page.locator('#formDialogOk').click();assert.match(await page.locator('#formDialogError').innerText(),/不能为空/);
   assert.equal(await page.locator('#fld_reason').getAttribute('aria-invalid'),'true');await page.keyboard.press('Escape');assert.equal(posts.length,0);
  });
  await check('失败保留原因、重试复用编号、双击仅提交一次',async()=>{
   failPost=true;await page.locator('[data-session-revoke]').nth(1).click();await page.locator('#fld_reason').fill('设备遗失');
   await page.locator('#formDialogOk').click();await page.locator('#formDialogError').filter({hasText:'操作可能已提交'}).waitFor();assert.equal(await page.locator('#fld_reason').inputValue(),'设备遗失');
   const before=posts.length;slowPost=true;await page.locator('#formDialogOk').evaluate(button=>{button.click();button.click();});
   await page.locator('#formDialog[open]').waitFor({state:'hidden'});await ready();slowPost=false;
   assert.equal(posts.length,before+1);assert.equal(posts.at(-1).body.requestId,posts.at(-2).body.requestId);assert.match(await page.locator('.session-notice').innerText(),/IAM 会话已撤销/);
  });
  await check('管理员目标查询、空状态与返回自己',async()=>{
   await query('missing');await ready();assert.equal(await page.locator('.session-empty').count(),1);assert.match(queries.at(-1),/^\/users\/missing\/sessions/);
   await page.locator('#session-own').click();await ready();assert.equal(await page.locator('#session-user').inputValue(),'');
  });
  await check('只读管理隐藏单条与全部撤销',async()=>{
   readOnly=true;await query('user-a');await ready();assert.equal(await page.locator('[data-session-revoke]').count(),0);assert.equal(await page.locator('#session-all').count(),0);readOnly=false;
  });
  await check('403 与 503 查询失败可返回自己恢复',async()=>{
   deny=true;await page.locator('#refresh').click();await page.locator('#session-load-error').waitFor();assert.match(await page.locator('#error').innerText(),/查看用户会话/);assert.equal(await page.locator('#authNotice').isVisible(),false);
   deny=false;await page.locator('#session-back-own').click();await ready();failQuery=true;await page.locator('#refresh').click();await page.locator('#session-load-error').waitFor();
   failQuery=false;await page.locator('#refresh').click();await ready();
  });
  await check('撤销全部固定目标与幂等编号，重试修改原因必须重开',async()=>{
   await query('user-a');await ready();failPost=true;await page.locator('#session-all').click();await page.locator('#fld_reason').fill('账号恢复');await page.locator('#formDialogOk').click();
   await page.locator('#formDialogError').filter({hasText:'操作可能已提交'}).waitFor();const before=posts.length;
   await page.locator('#fld_reason').fill('不同原因');await page.locator('#formDialogOk').click();assert.match(await page.locator('#formDialogError').innerText(),/保留原原因/);assert.equal(posts.length,before);
   await page.locator('#fld_reason').fill('账号恢复');await page.locator('#formDialogOk').click();await page.locator('#formDialog[open]').waitFor({state:'hidden'});await ready();
   assert.equal(posts.at(-1).body.requestId,posts.at(-2).body.requestId);assert.equal(posts.at(-1).endpoint,'/users/user-a/sessions/revoke-all');
  });
  await check('切换页面后迟到列表不覆盖新内容',async()=>{
   slow=true;await page.locator('#refresh').click();await sleep(30);await page.locator('[data-view="users"]').click();await page.getByRole('button',{name:'新增用户',exact:true}).waitFor();await sleep(400);
   assert.equal(await page.locator('#session-panel').count(),0);slow=false;await open();
  });
  await check('手机页面无横向溢出、对话框焦点与 Escape',async()=>{
   await page.setViewportSize({width:390,height:844});assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
   await page.locator('[data-session-revoke]').nth(1).click();assert.equal(await page.evaluate(()=>document.getElementById('formDialog').contains(document.activeElement)),true);
   await page.screenshot({path:path.join(output,'sessions-mobile-dialog.png'),fullPage:true});await page.keyboard.press('Escape');assert.equal(await page.locator('#formDialog').evaluate(x=>x.open),false);
  });
  await check('401 展示重新登录提示且保留恢复入口',async()=>{
   force401=true;await page.locator('#refresh').click();await page.locator('#session-load-error').waitFor();assert.equal(await page.locator('#authNotice').isVisible(),true);force401=false;
   await page.locator('#refresh').click();await ready();
  });
  await check('迟到撤销结果不清除随后建立的新登录令牌',async()=>{
   slowPost=true;await page.locator('[data-session-revoke="'+rows[0].id+'"]').click();await page.locator('#fld_reason').fill('撤销旧登录');await page.locator('#formDialogOk').click();
   await page.evaluate(()=>localStorage.setItem('industrial_access_token','newer-session-token'));
   await page.locator('#formDialog[open]').waitFor({state:'hidden'});await ready();slowPost=false;
   assert.equal(await page.evaluate(()=>localStorage.getItem('industrial_access_token')),'newer-session-token');
   rows[0].status='Active';rows[0].canRevoke=true;await page.locator('#refresh').click();await ready();
  });
  await check('撤销当前会话清除令牌与旧内容',async()=>{
   await page.locator('[data-session-revoke="'+rows[0].id+'"]').click();await page.locator('#fld_reason').fill('退出本机');await page.locator('#formDialogOk').click();
   await page.locator('#formDialog[open]').waitFor({state:'hidden'});assert.equal(await page.evaluate(()=>localStorage.getItem('industrial_access_token')),null);
   assert.match(await page.locator('#content').innerText(),/当前 IAM 会话已撤销/);assert.equal(await page.locator('.session-table').count(),0);
  });
  assert.deepEqual(errors,[]);fs.writeFileSync(path.join(output,'sessions-ui-results.json'),JSON.stringify({kind:'real-ui-mocked-IAM-HTTP',passed:results.length,results,errors},null,2));
 }catch(error){await page.screenshot({path:path.join(output,'sessions-failure.png'),fullPage:true});console.log('PAGE ERRORS',errors);throw error;}
 finally{await browser.close();server.close();}
})().catch(error=>{console.error(error);server.close();process.exitCode=1;});
