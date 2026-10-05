(function () {
    'use strict';
    let opened = false;
    async function post(path, body) {
        const controller = new AbortController(), timer = setTimeout(() => controller.abort(), 15000);
        try {
            const response = await fetch(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, credentials: 'include', body: JSON.stringify(body), signal: controller.signal });
            const data = await response.json().catch(() => null);
            if (!response.ok) throw new Error(data?.error || (window.SecurityText?.literal('MFA 服务暂不可用，请重试。') ?? 'MFA 服务暂不可用，请重试。')); return data;
        } finally { clearTimeout(timer); }
    }
    async function handleLogin(data) {
        if (!data?.mfaRequired) return false;
        if (!data.challengeToken) throw new Error((window.SecurityText?.literal('未收到 MFA 凭证，请重新登录。') ?? '未收到 MFA 凭证，请重新登录。'));
        if (opened) throw new Error((window.SecurityText?.literal('请先完成当前 MFA 操作。') ?? '请先完成当前 MFA 操作。')); opened = true;
        let token = data.challengeToken, busy = false, succeeded = false, enrollment = !!data.enrollmentRequired;
        const trigger = document.activeElement, d = document.createElement('dialog');
        d.className = 'credential-dialog'; d.setAttribute('aria-labelledby', 'mfa-title');
        d.innerHTML = (window.SecurityText?.literal('<form novalidate><h2 id="mfa-title"></h2><div id="mfa-body"></div><p id="mfa-error" role="alert"></p><div class="credential-actions"><button type="button" id="mfa-cancel">取消</button><button type="submit" id="mfa-submit">验证</button></div></form>') ?? '<form novalidate><h2 id="mfa-title"></h2><div id="mfa-body"></div><p id="mfa-error" role="alert"></p><div class="credential-actions"><button type="button" id="mfa-cancel">取消</button><button type="submit" id="mfa-submit">验证</button></div></form>');
        d.querySelector('h2').textContent = enrollment ? (window.SecurityText?.literal('设置身份验证器') ?? '设置身份验证器') : (window.SecurityText?.literal('验证第二因素') ?? '验证第二因素'); document.body.append(d);
        const body = d.querySelector('#mfa-body'), error = d.querySelector('#mfa-error');
        function codeInput() {
            const label = document.createElement('label'); label.htmlFor = 'mfa-code'; label.textContent = enrollment ? (window.SecurityText?.literal('身份验证器中的 6 位验证码') ?? '身份验证器中的 6 位验证码') : (window.SecurityText?.literal('验证码或恢复码') ?? '验证码或恢复码');
            const input = document.createElement('input'); input.id = 'mfa-code'; input.autocomplete = 'one-time-code'; input.maxLength = 64; input.setAttribute('aria-describedby', 'mfa-error'); body.append(label, input);
            if (!enrollment) { const choice = document.createElement('label'); choice.className = 'mfa-recovery-choice'; choice.innerHTML = (window.SecurityText?.literal('<input id="mfa-recovery" type="checkbox">使用一次性恢复码') ?? '<input id="mfa-recovery" type="checkbox">使用一次性恢复码'); body.append(choice); }
        }
        const complete = new Promise(resolve => d.addEventListener('close', () => {
            token = null; d.querySelectorAll('input').forEach(x => x.value = ''); body.replaceChildren(); d.remove(); opened = false;
            if (trigger?.isConnected) trigger.focus(); resolve(succeeded);
        }, { once: true }));
        d.querySelector('#mfa-cancel').onclick = () => { if (!busy) d.close(); };
        d.addEventListener('cancel', event => { if (busy) event.preventDefault(); }); d.showModal();
        try {
            if (enrollment) {
                body.textContent = (window.SecurityText?.literal('正在创建验证器密钥…') ?? '正在创建验证器密钥…'); const setup = await post('/account/mfa/enroll', { challengeToken: token });
                if (!d.open) return true; body.replaceChildren();
                const hint = document.createElement('p'); hint.textContent = (window.SecurityText?.literal('在身份验证器中输入此设置密钥。密钥只在本次设置期间显示。') ?? '在身份验证器中输入此设置密钥。密钥只在本次设置期间显示。');
                const key = document.createElement('code'); key.className = 'mfa-manual-key'; key.textContent = setup.manualKey;
                const link = document.createElement('a'); link.textContent = (window.SecurityText?.literal('使用本机身份验证器打开') ?? '使用本机身份验证器打开'); link.href = setup.authenticatorUri;
                body.append(hint, key, link); codeInput();
            } else codeInput(); body.querySelector('input')?.focus();
        } catch (failure) { error.textContent = failure.message; }
        d.querySelector('form').onsubmit = async event => {
            event.preventDefault(); if (busy) return; error.textContent = '';
            const input = body.querySelector('#mfa-code'); if (!input?.value.trim()) { error.textContent = (window.SecurityText?.literal('请输入验证码。') ?? '请输入验证码。'); input?.focus(); return; }
            busy = true; d.setAttribute('aria-busy', 'true'); d.querySelectorAll('input,button').forEach(x => x.disabled = true);
            try {
                const result = await post(enrollment ? '/account/mfa/confirm' : '/platform/security/mfa/login', { challengeToken: token, code: input.value.trim(), useRecoveryCode: !!body.querySelector('#mfa-recovery')?.checked });
                if (enrollment) {
                    body.replaceChildren(); const hint = document.createElement('p'); hint.textContent = (window.SecurityText?.literal('MFA 已启用。请保存以下恢复码，每个只能使用一次；关闭后无法再查看。随后请重新登录。') ?? 'MFA 已启用。请保存以下恢复码，每个只能使用一次；关闭后无法再查看。随后请重新登录。');
                    const codes = document.createElement('pre'); codes.className = 'mfa-recovery-codes'; codes.textContent = result.recoveryCodes.join('\n'); body.append(hint, codes);
                    const save = d.querySelector('#mfa-submit'); save.type = 'button'; save.textContent = (window.SecurityText?.literal('已保存，重新登录') ?? '已保存，重新登录'); save.onclick = () => d.close();
                    token = null; d.querySelector('#mfa-cancel').textContent = (window.SecurityText?.literal('关闭') ?? '关闭');
                    localStorage.removeItem('industrial_access_token'); localStorage.removeItem('industrial_refresh_token'); window.dispatchEvent(new Event('iam-credentials-cleared'));
                } else { if (result?.authenticated !== true) throw new Error((window.SecurityText?.literal('未能确认 MFA 登录结果。') ?? '未能确认 MFA 登录结果。')); succeeded = true; d.close(); }
            } catch (failure) { error.textContent = failure.name === 'AbortError' ? (window.SecurityText?.literal('验证超时，请重新登录核对。') ?? '验证超时，请重新登录核对。') : failure.message; }
            finally { busy = false; d.setAttribute('aria-busy', 'false'); d.querySelectorAll('input,button').forEach(x => x.disabled = false); }
        };
        const loggedIn = await complete;
        const errorTarget = document.getElementById('error');
        if (!loggedIn && errorTarget) errorTarget.textContent = enrollment ? (window.SecurityText?.literal('请使用密码和身份验证器重新登录。') ?? '请使用密码和身份验证器重新登录。') : (window.SecurityText?.literal('尚未完成 MFA，请重新登录。') ?? '尚未完成 MFA，请重新登录。');
        return !loggedIn;
    }
    window.IamMfa = { handleLogin };
}());
