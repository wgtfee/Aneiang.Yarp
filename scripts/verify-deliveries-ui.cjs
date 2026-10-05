// Browser regression of real Security UI assets. IAM HTTP is mocked; no live notification is sent.
const fs=require('node:fs'),path=require('node:path'),http=require('node:http'),assert=require('node:assert/strict');
const {chromium}=require('playwright');
const root=path.resolve(__dirname,'..'),assets=path.join(root,'src/Aneiang.Yarp.Dashboard/wwwroot');
const output=process.env.CONSOLE_QA_OUTPUT||path.join(root,'docs/verification/2026-09-29');fs.mkdirSync(output,{recursive:true});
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
const rows=Array.from({length:26},(_,i)=>({id:(i+1).toString(16).padStart(32,'0'),userId:i%2?'user-b':'user-a',version:7,
 target:'https://mes.example · 4AC10F62BE',status:i<24?'Failed':i===24?'Pending':'Delivered',attempts:10,retryCount:0,lastError:i<24?'Http503':null,
 createdAt:'2026-09-29T01:00:00+00:00',nextAttemptAt:'2026-09-29T01:01:00+00:00',deliveredAt:i===25?'2026-09-29T01:02:00+00:00':null,
 isProcessing:false,targetConfigured:i!==23,canRetry:i<23,retryBlockedReason:i===23?'TargetNotConfigured':i>=24?'NotFailed':null}));
const posts=[],queries=[],history=new Map(),accepted=new Map(),results=[];
let deny=false,readOnly=false,slow=false,failRetry=true,slowRetry=false,failQuery=false;
const viewRow=row=>({...row,canRetry:row.canRetry&&!readOnly,retryBlockedReason:readOnly?'MissingPermission':row.retryBlockedReason});
(async()=>{
 await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
 const browser=await chromium.launch({channel:process.env.CONSOLE_QA_BROWSER||'msedge',headless:true});
 const page=await browser.newPage({viewport:{width:1440,height:1000}});
 const errors=[];page.on('pageerror',e=>errors.push(e.message));
 await page.addInitScript(()=>localStorage.setItem('industrial_access_token','isolated-test-token'));
 await page.route('**/api/iam/**',async route=>{
  const req=route.request(),url=new URL(req.url()),endpoint=url.pathname.slice('/api/iam'.length);
  if(endpoint==='/capabilities')return route.fulfill({json:['IAM.Administration']});
  if(endpoint==='/v2/users')return route.fulfill({json:{items:[{id:'user-a',userName:'operator',displayName:'操作员',enabled:true}],total:1,page:1,pageSize:25}});
  if(endpoint==='/users')return route.fulfill({json:[{id:'user-a',userName:'operator',displayName:'操作员',enabled:true,permissionVersion:7}]});
  if(endpoint==='/permission-deliveries'){
   queries.push(url.search);if(slow)await sleep(300);
   if(deny)return route.fulfill({status:403,json:{error:'没有查看权限投递记录的权限。'}});
   if(failQuery)return route.fulfill({status:503,json:{error:'test outage'}});
   const user=url.searchParams.get('userId'),status=url.searchParams.get('status'),n=Number(url.searchParams.get('page')||1),size=Number(url.searchParams.get('pageSize')||20);
   const scoped=rows.filter(x=>!user||x.userId===user),filtered=scoped.filter(x=>!status||x.status===status);
   return route.fulfill({json:{items:filtered.slice((n-1)*size,n*size).map(viewRow),total:filtered.length,page:n,pageSize:size,
    summary:{pending:scoped.filter(x=>x.status==='Pending').length,failed:scoped.filter(x=>x.status==='Failed').length,delivered:scoped.filter(x=>x.status==='Delivered').length,oldestPendingAt:'2026-09-29T01:00:00+00:00'}}});
  }
  const match=endpoint.match(/^\/permission-deliveries\/([^/]+)(\/retry)?$/);
  if(match){
   const row=rows.find(x=>x.id===match[1]);
   if(!match[2])return route.fulfill({json:{delivery:viewRow(row),retries:history.get(row.id)||[],totalRetries:(history.get(row.id)||[]).length}});
   const body=req.postDataJSON();posts.push({id:row.id,body});
   if(slowRetry)await sleep(250);
   if(failRetry){failRetry=false;return route.fulfill({status:503,json:{error:'test failure'}});}
   if(accepted.has(body.requestId))return route.fulfill({json:{requestId:body.requestId,deliveryId:row.id,alreadyAccepted:true}});
   if(body.expectedRetryCount!==row.retryCount||row.status!=='Failed')return route.fulfill({status:409,json:{code:'StaleDelivery',error:'记录状态已变化，请刷新后重试。'}});
   row.status='Pending';row.attempts=0;row.retryCount++;row.canRetry=false;row.retryBlockedReason='NotFailed';row.lastError=null;
   history.set(row.id,[{requestId:body.requestId,requestedBy:'operator',reason:body.reason,previousAttempts:10,previousError:'Http503',requestedAt:'2026-09-29T02:00:00+00:00'}]);
   accepted.set(body.requestId,true);return route.fulfill({json:{requestId:body.requestId,deliveryId:row.id,alreadyAccepted:false}});
  }
  return route.fulfill({json:[]});
 });
 const check=async(name,fn)=>{await fn();results.push({name,status:'passed'});console.log('PASS '+name);};
 const ready=()=>page.locator('#delivery-panel').waitFor();
 const open=async()=>{await page.locator('[data-view="deliveries"]').click();await ready();};
 const query=async(status,user='')=>{await page.locator('#delivery-status').selectOption(status);await page.locator('#delivery-user').fill(user);await page.getByRole('button',{name:'查询',exact:true}).click();await ready();};
 try{
  await page.goto('http://127.0.0.1:'+server.address().port+'/fixture');await page.getByRole('button',{name:'新增用户',exact:true}).waitFor();await open();
  await check('真实页面资源、默认失败列表、汇总与分页',async()=>{
   assert.equal(await page.locator('.delivery-table tbody tr').count(),20);assert.equal(await page.locator('#summary').innerText(),'当前显示 20 条 / 共 24 条');
   assert.deepEqual(await page.locator('.delivery-summary dd').allTextContents(),['1','24','1']);
   assert.equal(await page.getByLabel('投递状态',{exact:true}).inputValue(),'Failed');
   assert.equal(await page.getByRole('button',{name:'上一页'}).isDisabled(),true);
   await page.screenshot({path:path.join(output,'deliveries-desktop.png'),fullPage:true});
  });
  await check('下一页与已移除目标提示',async()=>{
   await page.getByRole('button',{name:'下一页'}).click();await ready();assert.equal(await page.locator('.delivery-table tbody tr').count(),4);
   const removed=page.locator('.delivery-table tbody tr').last();assert.equal(await removed.getByRole('button',{name:'重新投递'}).count(),0);assert.match(await removed.innerText(),/接收端已从配置移除/);
   assert.equal(await page.getByRole('button',{name:'下一页'}).isDisabled(),true);
  });
  await check('完整用户 ID 筛选与空结果恢复',async()=>{
   await query('Failed','missing');assert.equal(await page.getByText('当前条件下没有投递记录。可调整状态或清除筛选后查看。').isVisible(),true);
   await query('Failed','user-a');assert.equal(await page.locator('.delivery-table tbody tr').count(),12);assert.match(queries.at(-1),/userId=user-a/);
   await page.getByRole('button',{name:'清除筛选'}).click();await ready();assert.equal(await page.locator('#delivery-user').inputValue(),'');assert.equal(await page.locator('#delivery-status').inputValue(),'');
  });
  await check('取消重试不写入，必填原因可访问',async()=>{
   await page.getByRole('button',{name:'重新投递',exact:true}).first().click();await page.locator('#formDialog[open]').waitFor();
   const before=posts.length;await page.locator('#formDialogOk').click();assert.match(await page.locator('#formDialogError').innerText(),/不能为空/);assert.equal(posts.length,before);
   assert.equal(await page.locator('#fld_reason').getAttribute('aria-invalid'),'true');await page.locator('#formDialogCancel').click();assert.equal(posts.length,before);
  });
  await check('请求失败保留原因，再提交复用幂等编号且阻止双击',async()=>{
   await page.getByRole('button',{name:'重新投递',exact:true}).first().click();await page.locator('#fld_reason').fill('已恢复接收端');
   await page.locator('#formDialogOk').click();await page.locator('#formDialogError').filter({hasText:'请求失败'}).waitFor();
   assert.equal(await page.locator('#fld_reason').inputValue(),'已恢复接收端');const before=posts.length;slowRetry=true;
   await page.locator('#formDialogOk').evaluate(btn=>{btn.click();btn.click();});await page.locator('#formDialog[open]').waitFor({state:'hidden'});await ready();slowRetry=false;
   assert.equal(posts.length,before+1);assert.equal(posts.at(-1).body.requestId,posts.at(-2).body.requestId);assert.equal(posts.at(-1).body.expectedRetryCount,0);
   assert.match(await page.locator('.delivery-notice').innerText(),/已安排重新投递/);
  });
  await check('详情呈现失败原因与人工重试历史',async()=>{
   await page.locator('[data-delivery-detail="'+rows[0].id+'"]').click();await page.locator('#alertDialog[open]').waitFor();
   const text=await page.locator('#alertDialogMessage').innerText();assert.match(text,/已恢复接收端/);assert.match(text,/此前尝试：10/);assert.match(text,/共 1 条/);await page.locator('#alertDialogOk').click();
  });
  await check('过期页面重试返回冲突，保留表单且不误报成功',async()=>{
   const button=page.getByRole('button',{name:'重新投递',exact:true}).first();const id=await button.getAttribute('data-delivery-retry');await button.click();
   rows.find(x=>x.id===id).retryCount++;
   await page.locator('#fld_reason').fill('旧页面请求');await page.locator('#formDialogOk').click();await page.locator('#formDialogError').filter({hasText:'记录状态已变化'}).waitFor();
   assert.equal(await page.locator('#fld_reason').inputValue(),'旧页面请求');await page.locator('#formDialogCancel').click();
  });
  await check('查看权限不显示重试操作',async()=>{
   readOnly=true;await page.locator('#refresh').click();await ready();assert.equal(await page.getByRole('button',{name:'重新投递',exact:true}).count(),0);assert.match(await page.locator('.delivery-table').innerText(),/没有重新投递权限/);readOnly=false;
  });
  await check('403 与登录过期区分，失败查询可刷新恢复',async()=>{
   deny=true;await page.locator('#refresh').click();await page.locator('#error').filter({hasText:'没有查看权限'}).waitFor();assert.equal(await page.locator('#authNotice').isVisible(),false);deny=false;
   failQuery=true;await page.locator('#refresh').click();await page.locator('#error').filter({hasText:'请求失败'}).waitFor();failQuery=false;await page.locator('#refresh').click();await ready();
  });
  await check('切换页面后迟到列表不覆盖当前内容',async()=>{
   slow=true;await page.locator('#refresh').click();await sleep(30);await page.locator('[data-view="users"]').click();await page.getByRole('button',{name:'新增用户',exact:true}).waitFor();await sleep(340);
   assert.equal(await page.locator('#title').innerText(),'用户管理');assert.equal(await page.locator('#delivery-panel').count(),0);slow=false;await open();
  });
  await check('手机筛选与表格独立滚动，重试弹窗焦点与 Escape',async()=>{
   await page.setViewportSize({width:390,height:844});assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
   await page.getByRole('button',{name:'重新投递',exact:true}).first().click();await page.locator('#formDialog[open]').waitFor();
   assert.equal(await page.evaluate(()=>document.getElementById('formDialog').contains(document.activeElement)),true);
   await page.screenshot({path:path.join(output,'deliveries-mobile-dialog.png'),fullPage:true});await page.keyboard.press('Escape');assert.equal(await page.locator('#formDialog').evaluate(el=>el.open),false);
  });
  assert.deepEqual(errors,[]);fs.writeFileSync(path.join(output,'deliveries-ui-results.json'),JSON.stringify({kind:'real-ui-mocked-IAM-HTTP',passed:results.length,results,errors},null,2));
 }catch(error){await page.screenshot({path:path.join(output,'deliveries-failure.png'),fullPage:true});console.log('PAGE ERRORS',errors);throw error;}
 finally{await browser.close();server.close();}
})().catch(error=>{console.error(error);server.close();process.exitCode=1;});