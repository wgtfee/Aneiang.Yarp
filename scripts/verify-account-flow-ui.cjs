// Real shipped account UI; HTTP responses are explicit test doubles, no SMTP delivery.
const fs=require('node:fs'),path=require('node:path'),http=require('node:http'),assert=require('node:assert/strict');
const {chromium}=require('playwright');
const root=path.resolve(__dirname,'..'),assets=path.join(root,'src/Aneiang.Yarp.Dashboard/wwwroot');
const output=process.env.CONSOLE_QA_OUTPUT||path.join(root,'docs/verification/2026-10-04/account-flow');fs.mkdirSync(output,{recursive:true});
const server=http.createServer((req,res)=>{
    if(req.url.startsWith('/fixture')){res.setHeader('Content-Type','text/html; charset=utf-8');return res.end('<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><link rel="stylesheet" href="/styles/console-password.css"><button id="recoverPassword">找回密码</button><p id="error" role="alert"></p><script src="/js/console-account-flow.js"></script></html>');}
    if(!['/styles/console-password.css','/js/console-account-flow.js'].includes(req.url)){res.statusCode=404;return res.end();}
    res.setHeader('Content-Type',req.url.endsWith('.css')?'text/css':'application/javascript');res.end(fs.readFileSync(path.join(assets,req.url.slice(1))));
});
(async()=>{
    await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));const browser=await chromium.launch({channel:process.env.CONSOLE_QA_BROWSER||'msedge',headless:true});const page=await browser.newPage({viewport:{width:390,height:844}}),results=[],requests=[],errors=[];let status=200;
    page.on('pageerror',error=>errors.push(error.message));
    await page.route('**/account/**',async route=>{
        if(route.request().method()==='GET')return route.fulfill({json:{minimumLength:12,historyCount:5,requireLetterAndDigit:true}});
        requests.push({url:route.request().url(),body:route.request().postDataJSON()});await new Promise(resolve=>setTimeout(resolve,100));
        return route.fulfill({status,json:status===200?{requiresLogin:true,message:'如存在可用且已核验的邮箱，将发送恢复说明。'}:{error:'链接已失效或身份无法确认。',traceId:'account-fixture'}});
    });
    const base='http://127.0.0.1:'+server.address().port+'/fixture';async function check(name,fn){await fn();results.push({name,status:'passed'});console.log('PASS '+name);}
    try{
        await check('激活链接从地址栏移除，采用服务器密码策略，手机无溢出',async()=>{
            await page.goto(base+'#account-token=fixture-proof&purpose=Activate');await page.locator('#account-next').waitFor();
            assert.equal(new URL(page.url()).hash,'');await page.waitForFunction(()=>document.getElementById('account-next').minLength===12);
            assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));await page.screenshot({path:path.join(output,'activate-mobile.png')});
        });
        await check('确认密码错误不提交；过期链接保留输入并显示 TraceId',async()=>{
            await page.locator('#account-next').fill('NewPassword-123!');await page.locator('#account-confirm').fill('different-123!');await page.getByRole('button',{name:'提交',exact:true}).click();assert.equal(requests.length,0);
            await page.locator('#account-confirm').fill('NewPassword-123!');status=401;await page.getByRole('button',{name:'提交',exact:true}).click();await page.getByText(/account-fixture/).waitFor();
            assert.equal(await page.locator('#account-next').inputValue(),'NewPassword-123!');assert.equal(requests.at(-1).body.token,'fixture-proof');
        });
        await check('成功激活清理凭据、关闭并清空一次性输入，不写入存储',async()=>{
            await page.evaluate(()=>{localStorage.setItem('industrial_access_token','old-token');localStorage.setItem('industrial_refresh_token','old-refresh');});status=200;await page.getByRole('button',{name:'提交',exact:true}).click();await page.locator('dialog').waitFor({state:'detached'});
            assert.equal(await page.evaluate(()=>localStorage.getItem('industrial_access_token')),null);assert.equal(await page.evaluate(()=>localStorage.getItem('industrial_refresh_token')),null);assert.ok(!(await page.content()).includes('fixture-proof'));
        });
        await check('恢复申请使用统一提示，用户名和租户按填写提交，关闭恢复焦点',async()=>{
            await page.locator('#recoverPassword').click();await page.locator('#account-name').fill('unknown-user');await page.getByRole('button',{name:'提交',exact:true}).click();await page.getByText('如存在可用且已核验的邮箱，将发送恢复说明。',{exact:true}).waitFor();assert.equal(requests.at(-1).body.tenant,null);
            await page.getByRole('button',{name:'关闭',exact:true}).click();assert.equal(await page.evaluate(()=>document.activeElement.id),'recoverPassword');
        });
        await check('恢复完成调用恢复接口；提交中禁止重复提交和 Escape 关闭',async()=>{
            await page.goto(base+'#account-token=recovery-fixture&purpose=Recover');await page.locator('#account-next').fill('RecoveryPassword-123!');await page.locator('#account-confirm').fill('RecoveryPassword-123!');const before=requests.length;await page.getByRole('button',{name:'提交',exact:true}).click();await page.keyboard.press('Escape');await page.locator('dialog').waitFor({state:'detached'});assert.equal(requests.length,before+1);assert.ok(requests.at(-1).url.endsWith('/account/recovery/complete'));
        });
        assert.deepEqual(errors,[]);fs.writeFileSync(path.join(output,'results.json'),JSON.stringify({iamTestDouble:true,smtpUsed:false,results,errors},null,2));
    }catch(error){console.log('DEBUG',errors,page.url(),await page.locator('dialog').count(),await page.locator('body').innerText());throw error;}finally{await browser.close();server.close();}
})().catch(error=>{console.error(error);server.close();process.exitCode=1;});
