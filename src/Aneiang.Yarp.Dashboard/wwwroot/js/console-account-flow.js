(function () {
    'use strict';
    let opened = false;
    async function post(path, body) {
        const response = await fetch(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, credentials: 'include', body: JSON.stringify(body), signal: AbortSignal.timeout(15000) });
        const data = await response.json().catch(() => null); if (!response.ok) throw new Error((data?.error || (window.SecurityText?.literal('账号请求失败，请重试。') ?? '账号请求失败，请重试。')) + (data?.traceId ? ' TraceId: ' + data.traceId : '')); return data;
    }
    function dialog(title, content) {
        if (opened) return null; opened = true;
        const trigger = document.activeElement, d = document.createElement('dialog'); d.className = 'credential-dialog'; d.setAttribute('aria-labelledby', 'account-flow-title');
        d.innerHTML = '<form><h2 id="account-flow-title"></h2>' + content + (window.SecurityText?.literal('<p id="account-flow-error" role="alert"></p><div class="credential-actions"><button id="account-flow-close" type="button">关闭</button><button type="submit">提交</button></div></form>') ?? '<p id="account-flow-error" role="alert"></p><div class="credential-actions"><button id="account-flow-close" type="button">关闭</button><button type="submit">提交</button></div></form>');
        d.querySelector('h2').textContent = title; document.body.append(d); d.addEventListener('close', () => { d.querySelectorAll('input').forEach(x => x.value = ''); d.replaceChildren(); d.remove(); opened = false; if (trigger?.isConnected) trigger.focus();if(new URLSearchParams(location.hash.slice(1)).has('account-token'))queueMicrotask(complete); }, { once: true });
        d.querySelector('#account-flow-close').onclick = () => { if (d.getAttribute('aria-busy') !== 'true') d.close(); }; d.oncancel = event => { if (d.getAttribute('aria-busy') === 'true') event.preventDefault(); };
        d.showModal(); d.querySelector('input')?.focus(); return d;
    }
    function submit(d, action) {
        d.querySelector('form').onsubmit = async event => {
            event.preventDefault(); if (d.getAttribute('aria-busy') === 'true') return;
            d.querySelector('[role=alert]').textContent = ''; if (!d.querySelector('form').reportValidity()) return;
            d.setAttribute('aria-busy', 'true'); d.querySelectorAll('input,button').forEach(x => x.disabled = true);
            try { await action(); } catch (f) { d.querySelector('[role=alert]').textContent = f.name === 'TimeoutError' ? (window.SecurityText?.literal('请求超时，可能已提交；请重新登录核对。') ?? '请求超时，可能已提交；请重新登录核对。') : f.message; }
            finally { d.setAttribute('aria-busy', 'false'); d.querySelectorAll('input,button').forEach(x => x.disabled = false); }
        };
    }
    async function recover() {
        const d = dialog((window.SecurityText?.literal('申请密码恢复') ?? '申请密码恢复'), (window.SecurityText?.literal('<p>恢复邮件只会发送到已核验邮箱；没有可用邮箱时，请联系管理员核对身份。</p><label for="account-name">用户名</label><input id="account-name" maxlength="100" required autocomplete="username"><label for="account-tenant">租户（仅存在相同用户名时填写）</label><input id="account-tenant" maxlength="100">') ?? '<p>恢复邮件只会发送到已核验邮箱；没有可用邮箱时，请联系管理员核对身份。</p><label for="account-name">用户名</label><input id="account-name" maxlength="100" required autocomplete="username"><label for="account-tenant">租户（仅存在相同用户名时填写）</label><input id="account-tenant" maxlength="100">')); if (!d) return;
        submit(d, async () => {
            const result = await post('/account/recovery/request', { userName: d.querySelector('#account-name').value.trim(), tenant: d.querySelector('#account-tenant').value.trim() || null });
            d.querySelector('form').onsubmit = event => event.preventDefault(); const message = document.createElement('p'); message.setAttribute('role', 'status'); message.textContent = result.message; d.querySelectorAll('label,input,button[type=submit]').forEach(x => x.remove()); d.querySelector('h2').after(message);
        });
    }
    async function complete() {
        if(opened)return;
        const params = new URLSearchParams(location.hash.slice(1)), token = params.get('account-token'), purpose = params.get('purpose'); if (!token || !['Activate', 'Recover'].includes(purpose)) return;
        history.replaceState({}, '', location.pathname + location.search); let proof = token;
        const d = dialog(purpose === 'Activate' ? (window.SecurityText?.literal('激活平台账号') ?? '激活平台账号') : (window.SecurityText?.literal('设置恢复后的新密码') ?? '设置恢复后的新密码'), (window.SecurityText?.literal('<p>此链接有时限且只能使用一次。设置新密码后重新登录；已经启用的 MFA 会保留。</p><label for="account-next">新密码</label><input id="account-next" type="password" autocomplete="new-password" minlength="8" maxlength="128" required><label for="account-confirm">确认新密码</label><input id="account-confirm" type="password" autocomplete="new-password" minlength="8" maxlength="128" required>') ?? '<p>此链接有时限且只能使用一次。设置新密码后重新登录；已经启用的 MFA 会保留。</p><label for="account-next">新密码</label><input id="account-next" type="password" autocomplete="new-password" minlength="8" maxlength="128" required><label for="account-confirm">确认新密码</label><input id="account-confirm" type="password" autocomplete="new-password" minlength="8" maxlength="128" required>')); if (!d) return;
        d.addEventListener('close', () => proof = null, { once: true });
        fetch('/account/policy',{credentials:'include',signal:AbortSignal.timeout(5000)}).then(response=>{if(!response.ok)throw new Error();return response.json();}).then(policy=>{
            if(!d.open||!Number.isInteger(policy.minimumLength)||policy.minimumLength<8||policy.minimumLength>128)return;
            d.querySelectorAll('input[type=password]').forEach(input=>input.minLength=policy.minimumLength);
            d.querySelector('p').textContent=(window.SecurityText?.literal('密码至少 ') ?? '密码至少 ')+policy.minimumLength+(window.SecurityText?.literal(' 个字符') ?? ' 个字符')+(policy.requireLetterAndDigit?(window.SecurityText?.literal('，需同时包含字母和数字') ?? '，需同时包含字母和数字'):'')+(window.SecurityText?.literal('；最近 ') ?? '；最近 ')+policy.historyCount+(window.SecurityText?.literal(' 个历史密码不能重复。此链接只能使用一次；已启用的 MFA 会保留。') ?? ' 个历史密码不能重复。此链接只能使用一次；已启用的 MFA 会保留。');
        }).catch(()=>{if(d.open)d.querySelector('p').textContent+=(window.SecurityText?.literal(' 当前密码策略暂不可用，提交时仍由服务器校验。') ?? ' 当前密码策略暂不可用，提交时仍由服务器校验。');});
        submit(d, async () => {
            if (d.querySelector('#account-next').value !== d.querySelector('#account-confirm').value) throw new Error((window.SecurityText?.literal('两次密码不一致。') ?? '两次密码不一致。'));
            await post(purpose === 'Activate' ? '/account/activate' : '/account/recovery/complete', { token: proof, newPassword: d.querySelector('#account-next').value });
            localStorage.removeItem('industrial_access_token'); localStorage.removeItem('industrial_refresh_token'); window.dispatchEvent(new Event('iam-credentials-cleared')); d.close();
            const target = document.getElementById('error'); if (target) target.textContent = (window.SecurityText?.literal('密码已设置，请使用新密码重新登录。') ?? '密码已设置，请使用新密码重新登录。');
        });
    }
    document.getElementById('recoverPassword')?.addEventListener('click', recover);
    window.addEventListener('hashchange',complete); complete();
    window.IamAccountFlow = { recover, complete };
}());
