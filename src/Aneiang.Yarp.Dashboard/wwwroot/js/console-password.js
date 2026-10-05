(function () {
    'use strict';
    let opened = false;
    let mfaModule;
    function loadMfa() {
        if (window.IamMfa) return Promise.resolve(window.IamMfa);
        return mfaModule ||= new Promise((resolve,reject)=>{
            const script=document.createElement('script');script.src='/_content/Aneiang.Yarp.Dashboard/js/console-mfa.js';
            script.onload=()=>resolve(window.IamMfa);script.onerror=()=>{mfaModule=null;reject(new Error((window.SecurityText?.literal('MFA 页面加载失败，请刷新重试。') ?? 'MFA 页面加载失败，请刷新重试。')));};document.head.append(script);
        });
    }
    async function post(url, body, bearer) {
        const controller = new AbortController(), timer = setTimeout(() => controller.abort(), 15000);
        try {
            const headers = { 'Content-Type': 'application/json' };
            if (bearer) headers.Authorization = 'Bearer ' + bearer;
            const response = await fetch(url, { method: 'POST', headers, credentials: 'include', body: JSON.stringify(body), signal: controller.signal });
            const data = await response.json().catch(() => null);
            if (!response.ok) throw new Error(response.status < 500 && data?.error ? data.error : (window.SecurityText?.literal('账号服务暂不可用，请稍后重试。') ?? '账号服务暂不可用，请稍后重试。'));
            if (!data?.passwordChanged) throw new Error((window.SecurityText?.literal('未能确认改密结果，请重新登录核对。') ?? '未能确认改密结果，请重新登录核对。'));
        } catch (error) { throw new Error(error.name === 'AbortError' ? (window.SecurityText?.literal('请求超时，结果可能已提交；请先使用新密码重新登录核对。') ?? '请求超时，结果可能已提交；请先使用新密码重新登录核对。') : error.message); }
        finally { clearTimeout(timer); }
    }
    function open(changeToken) {
        if (opened) return Promise.resolve(false);
        opened = true;
        let proof = changeToken, changed = false, busy = false;
        const required = Boolean(proof), trigger = document.activeElement;
        const dialog = document.createElement('dialog');
        dialog.className = 'credential-dialog'; dialog.setAttribute('aria-labelledby', 'credential-title');
        dialog.innerHTML = '<form novalidate><h2 id="credential-title">' + (required ? (window.SecurityText?.literal('首次登录，请修改初始密码') ?? '首次登录，请修改初始密码') : (window.SecurityText?.literal('修改我的密码') ?? '修改我的密码')) + '</h2>'
            + (window.SecurityText?.literal('<p id="credential-hint">密码为 8–128 个字符，首尾空格属于密码。完成后需要重新登录。</p>') ?? '<p id="credential-hint">密码为 8–128 个字符，首尾空格属于密码。完成后需要重新登录。</p>')
            + (required ? '' : (window.SecurityText?.literal('<label for="credential-current">当前密码</label><input id="credential-current" type="password" autocomplete="current-password" required aria-describedby="credential-error">') ?? '<label for="credential-current">当前密码</label><input id="credential-current" type="password" autocomplete="current-password" required aria-describedby="credential-error">'))
            + (window.SecurityText?.literal('<label for="credential-new">新密码</label><input id="credential-new" type="password" autocomplete="new-password" required maxlength="128" aria-describedby="credential-hint credential-error">') ?? '<label for="credential-new">新密码</label><input id="credential-new" type="password" autocomplete="new-password" required maxlength="128" aria-describedby="credential-hint credential-error">')
            + (window.SecurityText?.literal('<label for="credential-confirm">确认新密码</label><input id="credential-confirm" type="password" autocomplete="new-password" required maxlength="128" aria-describedby="credential-error">') ?? '<label for="credential-confirm">确认新密码</label><input id="credential-confirm" type="password" autocomplete="new-password" required maxlength="128" aria-describedby="credential-error">')
            + (window.SecurityText?.literal('<p id="credential-error" role="alert"></p><div class="credential-actions"><button type="button" class="credential-cancel">取消</button><button type="submit">保存新密码</button></div></form>') ?? '<p id="credential-error" role="alert"></p><div class="credential-actions"><button type="button" class="credential-cancel">取消</button><button type="submit">保存新密码</button></div></form>');
        document.body.append(dialog);
        const form = dialog.querySelector('form'), error = dialog.querySelector('#credential-error');
        const next = dialog.querySelector('#credential-new'), confirm = dialog.querySelector('#credential-confirm'), current = dialog.querySelector('#credential-current');
        fetch('/account/policy',{credentials:'include',signal:AbortSignal.timeout(5000)}).then(response=>{if(!response.ok)throw new Error();return response.json();}).then(policy=>{
            if(!dialog.open||!Number.isInteger(policy.minimumLength)||policy.minimumLength<8||policy.minimumLength>128)return;
            next.minLength=confirm.minLength=policy.minimumLength;
            dialog.querySelector('#credential-hint').textContent=(window.SecurityText?.literal('密码为 ') ?? '密码为 ')+policy.minimumLength+(window.SecurityText?.literal('–128 个字符') ?? '–128 个字符')+(policy.requireLetterAndDigit?(window.SecurityText?.literal('，需包含字母和数字') ?? '，需包含字母和数字'):'')+(window.SecurityText?.literal('；最近 ') ?? '；最近 ')+policy.historyCount+(window.SecurityText?.literal(' 个历史密码不能重复。首尾空格属于密码，完成后需要重新登录。') ?? ' 个历史密码不能重复。首尾空格属于密码，完成后需要重新登录。');
        }).catch(()=>{if(dialog.open)dialog.querySelector('#credential-hint').textContent=(window.SecurityText?.literal('当前密码策略暂不可用，提交时由服务器校验。完成后需要重新登录。') ?? '当前密码策略暂不可用，提交时由服务器校验。完成后需要重新登录。');});
        form.addEventListener('submit', async event => {
            event.preventDefault(); if (busy) return;
            error.textContent = ''; dialog.querySelectorAll('input').forEach(input => input.removeAttribute('aria-invalid'));
            let invalid, message;
            if (current && !current.value) { invalid = current; message = (window.SecurityText?.literal('请输入当前密码。') ?? '请输入当前密码。'); }
            else if (next.value.length < Math.max(8,next.minLength) || next.value.length > 128 || !next.value.trim()) { invalid = next; message = (window.SecurityText?.literal('新密码必须为 ') ?? '新密码必须为 ')+Math.max(8,next.minLength)+(window.SecurityText?.literal('–128 个字符，不能全为空白。') ?? '–128 个字符，不能全为空白。'); }
            else if (next.value !== confirm.value) { invalid = confirm; message = (window.SecurityText?.literal('两次输入的新密码不一致。') ?? '两次输入的新密码不一致。'); }
            if (invalid) { error.textContent = message; invalid.setAttribute('aria-invalid', 'true'); invalid.focus(); return; }
            busy = true; dialog.setAttribute('aria-busy', 'true');
            dialog.querySelectorAll('input,button').forEach(element => element.disabled = true);
            try {
                await post(required ? '/platform/security/change-password' : '/api/iam/me/password', required
                    ? { changeToken: proof, newPassword: next.value } : { currentPassword: current.value, newPassword: next.value },
                    required ? null : localStorage.getItem('industrial_access_token'));
                for(const key of ['industrial_access_token','industrial_refresh_token','industrial_pkce_state','industrial_pkce_verifier','industrial_login_return_url'])localStorage.removeItem(key);
                window.dispatchEvent(new Event('iam-credentials-cleared'));
                changed = true; dialog.close();
            } catch (failure) { error.textContent = failure.message; }
            finally { busy = false; dialog.setAttribute('aria-busy', 'false'); dialog.querySelectorAll('input,button').forEach(element => element.disabled = false); }
        });
        dialog.querySelector('.credential-cancel').onclick = () => { if (!busy) dialog.close(); };
        dialog.addEventListener('cancel', event => { if (busy) event.preventDefault(); });
        return new Promise(resolve => {
            dialog.addEventListener('close', () => {
                proof = null; dialog.querySelectorAll('input').forEach(input => input.value = ''); dialog.remove(); opened = false;
                if (trigger?.isConnected) trigger.focus(); resolve(changed);
            }, { once: true });
            dialog.showModal(); (current || next).focus();
        });
    }
    window.IamPassword = {
        handleLogin: async function (data) {
            if(data?.mfaRequired)return (await loadMfa()).handleLogin(data);
            if (data?.passwordChangeRequired) {
                if (!data.changeToken) throw new Error((window.SecurityText?.literal('未收到改密凭证，请重新登录。') ?? '未收到改密凭证，请重新登录。'));
                for(const key of ['industrial_access_token','industrial_refresh_token','industrial_pkce_state','industrial_pkce_verifier','industrial_login_return_url'])localStorage.removeItem(key);
                window.dispatchEvent(new Event('iam-credentials-cleared'));
                const changed = await open(data.changeToken);
                document.getElementById('error').textContent = changed ? (window.SecurityText?.literal('密码已更新，请使用新密码重新登录。') ?? '密码已更新，请使用新密码重新登录。') : (window.SecurityText?.literal('尚未完成首次改密，请重新登录后继续。') ?? '尚未完成首次改密，请重新登录后继续。');
                return true;
            }
            if (data?.authenticated !== true) throw new Error((window.SecurityText?.literal('未能确认 IAM 登录状态，请重试。') ?? '未能确认 IAM 登录状态，请重试。'));
            return false;
        }
    };
    document.getElementById('changeOwnPassword')?.addEventListener('click', async () => {
        if (!localStorage.getItem('industrial_access_token')) { document.getElementById('error').textContent = (window.SecurityText?.literal('请先完成 IAM 登录。') ?? '请先完成 IAM 登录。'); return; }
        if (await open(null)) {
            // The credential update is already committed; a local logout failure must not imply it failed.
            try { await fetch('/platform/security/logout', { method: 'POST', credentials: 'include' }); } catch (_) { }
            document.getElementById('authNotice').style.display = 'block';
            document.getElementById('content').textContent = (window.SecurityText?.literal('密码已更新，请重新登录后继续。') ?? '密码已更新，请重新登录后继续。');
            document.getElementById('error').textContent = (window.SecurityText?.literal('密码已更新，请使用新密码重新登录。') ?? '密码已更新，请使用新密码重新登录。');
        }
    });
})();
