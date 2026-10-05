/* Durable IAM login sessions. Reuses the native security-page form and its busy/error handling. */
(function () {
    'use strict';
    const filter = { userId: '', page: 1, pageSize: 20 };
    let notice = '';
    const statuses = { Active: (window.SecurityText?.literal('有效') ?? '有效'), Revoked: (window.SecurityText?.literal('已撤销') ?? '已撤销'), CredentialChanged: (window.SecurityText?.literal('凭据已更新') ?? '凭据已更新'), Expired: (window.SecurityText?.literal('已过期') ?? '已过期'), AccountUnavailable: (window.SecurityText?.literal('账号不可用') ?? '账号不可用') };
    const date = value => value ? new Date(value).toLocaleString(window.__dashboard?.CURRENT_LOCALE||'zh-CN', { hour12: false }) : '—';
    const base = () => filter.userId ? '/users/' + encodeURIComponent(filter.userId) + '/sessions' : '/me/sessions';
    function revoke(context, item, result, endpoint) {
        // Captured target and command id survive retries; a late response must never target another user's list.
        const requestId = crypto.randomUUID();
        let submittedReason = null;
        context.formDialog(item ? (window.SecurityText?.literal('撤销这次 IAM 登录') ?? '撤销这次 IAM 登录') : (window.SecurityText?.literal('撤销该用户全部 IAM 会话') ?? '撤销该用户全部 IAM 会话'), [
            { key: 'reason', label: (window.SecurityText?.literal('撤销原因') ?? '撤销原因'), required: true, maxLength: 500, placeholder: (window.SecurityText?.literal('请勿填写密码或密钥') ?? '请勿填写密码或密钥') }
        ], async values => {
            if (submittedReason !== null && submittedReason !== values.reason)
                throw new Error((window.SecurityText?.literal('重试时请保留原原因；要更改原因，请取消并重新打开。') ?? '重试时请保留原原因；要更改原因，请取消并重新打开。'));
            submittedReason = values.reason;
            const submittedToken = localStorage.getItem('industrial_access_token');
            let response;
            try {
                response = await context.api(endpoint + (item ? '/' + encodeURIComponent(item.id) + '/revoke' : '/revoke-all'), {
                    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ requestId, reason: values.reason })
                });
            } catch (error) {
                throw new Error(error.message + (window.SecurityText?.literal(' 操作可能已提交，请刷新核对；撤销当前会话后需重新登录。') ?? ' 操作可能已提交，请刷新核对；撤销当前会话后需重新登录。'));
            }
            if (response.currentSessionRevoked && submittedToken === localStorage.getItem('industrial_access_token')) {
                localStorage.removeItem('industrial_access_token');
                window.dispatchEvent(new Event('iam-credentials-cleared'));
                // IAM revocation is already committed. Local Dashboard logout is best effort.
                try { await fetch('/platform/security/logout', { method: 'POST', credentials: 'include', signal: AbortSignal.timeout(5000) }); } catch (_) { }
                document.getElementById('content').textContent = (window.SecurityText?.literal('当前 IAM 会话已撤销，请重新登录。') ?? '当前 IAM 会话已撤销，请重新登录。');
                document.getElementById('error').textContent = '';
                return;
            }
            notice = response.alreadyRevoked ? (window.SecurityText?.literal('该撤销请求已处理，没有重复撤销。') ?? '该撤销请求已处理，没有重复撤销。') : (window.SecurityText?.literal('IAM 会话已撤销。业务端已有登录按各自撤销策略处理。') ?? 'IAM 会话已撤销。业务端已有登录按各自撤销策略处理。');
            if (context.isCurrent()) await context.reload();
        });
        document.getElementById('formDialogHint').textContent = (window.SecurityText?.literal('用户 ') ?? '用户 ') + result.userId + (item ? (window.SecurityText?.literal(' · 会话 ') ?? ' · 会话 ') + item.id : (window.SecurityText?.literal(' · 包含当前已有的全部登录') ?? ' · 包含当前已有的全部登录'))
            + (window.SecurityText?.literal('。关联应用的后续授权与刷新会被拒绝；这不代表所有业务端已退出。') ?? '。关联应用的后续授权与刷新会被拒绝；这不代表所有业务端已退出。');
    }
    window.addEventListener('iam-credentials-cleared', () => { filter.userId = ''; filter.page = 1; notice = ''; });
    window.SecuritySessions = {
        render: async function (context) {
            const endpoint = base();
            let result;
            try { result = await context.api(endpoint + '?' + new URLSearchParams({ page: filter.page, pageSize: filter.pageSize })); }
            catch (error) {
                if (!context.isCurrent()) return;
                document.getElementById('error').textContent = error.message;
                document.getElementById('content').innerHTML = (window.SecurityText?.literal('<section id="session-load-error"><p>无法加载会话，请刷新重试，或返回自己的会话。</p><button type="button" class="secondary" id="session-back-own">返回我的会话</button></section>') ?? '<section id="session-load-error"><p>无法加载会话，请刷新重试，或返回自己的会话。</p><button type="button" class="secondary" id="session-back-own">返回我的会话</button></section>');
                document.getElementById('session-back-own').onclick = () => { filter.userId = ''; filter.page = 1; notice = ''; context.reload(); };
                return;
            }
            if (!context.isCurrent()) return;
            const pages = Math.max(1, Math.ceil(result.total / filter.pageSize));
            if (filter.page > pages) { filter.page = pages; await context.reload(); return; }
            const esc = context.esc;
            const rows = result.items.map(item => '<tr><td><strong>' + esc(item.id.slice(0, 8)) + '…</strong>'
                + (item.isCurrent ? (window.SecurityText?.literal('<br><span class="badge">当前会话</span>') ?? '<br><span class="badge">当前会话</span>') : '') + '<br><small class="session-agent">' + esc(item.userAgent || (window.SecurityText?.literal('未提供客户端信息') ?? '未提供客户端信息')) + '</small></td>'
                + '<td><span class="badge' + (item.status === 'Active' ? '' : ' off') + '">' + esc(statuses[item.status] || item.status) + '</span>'
                + (item.revokeReason ? '<br><small>' + esc(item.revokeReason) + '</small>' : '') + '</td>'
                + (window.SecurityText?.literal('<td>登录 ') ?? '<td>登录 ') + esc(date(item.createdAt)) + (window.SecurityText?.literal('<br>到期 ') ?? '<br>到期 ') + esc(date(item.expiresAt))
                + (item.revokedAt ? (window.SecurityText?.literal('<br>撤销 ') ?? '<br>撤销 ') + esc(date(item.revokedAt)) + (window.SecurityText?.literal('<br><small>操作者 ') ?? '<br><small>操作者 ') + esc(item.revokedBy) + '</small>' : '') + '</td>'
                + '<td>' + (item.clients.length ? item.clients.map(client => '<div>' + esc(client.clientId) + (window.SecurityText?.literal('<br><small>最近授权 ') ?? '<br><small>最近授权 ') + esc(date(client.lastAuthorizedAt)) + '</small></div>').join('') : (window.SecurityText?.literal('<span class="muted">尚未授权应用</span>') ?? '<span class="muted">尚未授权应用</span>')) + '</td>'
                + '<td>' + (item.canRevoke ? '<button class="secondary" type="button" data-session-revoke="' + esc(item.id) + (window.SecurityText?.literal('">撤销会话</button>') ?? '">撤销会话</button>') : (window.SecurityText?.literal('<span class="muted">不可撤销</span>') ?? '<span class="muted">不可撤销</span>')) + '</td></tr>');
            document.getElementById('content').innerHTML = (window.SecurityText?.literal('<section id="session-panel" aria-label="IAM 登录会话">') ?? '<section id="session-panel" aria-label="IAM 登录会话">')
                + (window.SecurityText?.literal('<p class="muted">一次正常 IAM 登录对应一条会话，可关联多个应用。此处显示已记录的登录，不统计实时在线人数。撤销后，IAM 拒绝该会话的后续访问、授权和刷新；业务端已有登录按各自策略处理。</p>') ?? '<p class="muted">一次正常 IAM 登录对应一条会话，可关联多个应用。此处显示已记录的登录，不统计实时在线人数。撤销后，IAM 拒绝该会话的后续访问、授权和刷新；业务端已有登录按各自策略处理。</p>')
                + '<p class="session-notice" role="status" aria-live="polite">' + esc(notice) + '</p>'
                + (window.SecurityText?.literal('<form id="session-filter" class="session-filters"><label for="session-user">用户 ID（留空查看自己）<input class="form-input" id="session-user" maxlength="36" autocomplete="off" value="') ?? '<form id="session-filter" class="session-filters"><label for="session-user">用户 ID（留空查看自己）<input class="form-input" id="session-user" maxlength="36" autocomplete="off" value="') + esc(filter.userId) + (window.SecurityText?.literal('" placeholder="管理员可输入完整用户 ID"></label>') ?? '" placeholder="管理员可输入完整用户 ID"></label>')
                + (window.SecurityText?.literal('<button type="submit" class="secondary">查询</button><button type="button" class="secondary" id="session-own">我的会话</button>') ?? '<button type="submit" class="secondary">查询</button><button type="button" class="secondary" id="session-own">我的会话</button>')
                + (result.canRevokeAll ? (window.SecurityText?.literal('<button type="button" class="secondary" id="session-all">撤销全部会话</button>') ?? '<button type="button" class="secondary" id="session-all">撤销全部会话</button>') : '') + '</form>'
                + (window.SecurityText?.literal('<p class="muted">当前用户：') ?? '<p class="muted">当前用户：') + esc(result.userId) + '</p><div class="session-table">'
                + (rows.length ? context.table([(window.SecurityText?.literal('登录 / 客户端信息') ?? '登录 / 客户端信息'), (window.SecurityText?.literal('状态') ?? '状态'), (window.SecurityText?.literal('时间') ?? '时间'), (window.SecurityText?.literal('关联应用') ?? '关联应用'), (window.SecurityText?.literal('操作') ?? '操作')], rows) : (window.SecurityText?.literal('<p class="session-empty">该用户暂无已记录的登录会话。</p>') ?? '<p class="session-empty">该用户暂无已记录的登录会话。</p>')) + '</div>'
                + '<div class="session-pagination"><button class="secondary" id="session-prev"' + (filter.page <= 1 ? ' disabled' : '') + (window.SecurityText?.literal('>上一页</button>') ?? '>上一页</button>')
                + (window.SecurityText?.literal('<span role="status">第 ') ?? '<span role="status">第 ') + result.page + ' / ' + pages + (window.SecurityText?.literal(' 页 · 共 ') ?? ' 页 · 共 ') + result.total + (window.SecurityText?.literal(' 条</span>') ?? ' 条</span>')
                + '<button class="secondary" id="session-next"' + (filter.page >= pages ? ' disabled' : '') + (window.SecurityText?.literal('>下一页</button></div></section>') ?? '>下一页</button></div></section>');
            document.getElementById('summary').textContent = (window.SecurityText?.literal('当前显示 ') ?? '当前显示 ') + result.items.length + (window.SecurityText?.literal(' 条 / 共 ') ?? ' 条 / 共 ') + result.total + (window.SecurityText?.literal(' 条') ?? ' 条');
            document.getElementById('session-filter').onsubmit = event => { event.preventDefault(); filter.userId = document.getElementById('session-user').value.trim(); filter.page = 1; notice = ''; context.reload(); };
            document.getElementById('session-own').onclick = () => { filter.userId = ''; filter.page = 1; notice = ''; context.reload(); };
            document.getElementById('session-prev').onclick = () => { filter.page--; context.reload(); };
            document.getElementById('session-next').onclick = () => { filter.page++; context.reload(); };
            document.getElementById('session-all')?.addEventListener('click', () => revoke(context, null, result, endpoint));
            document.querySelectorAll('[data-session-revoke]').forEach(button => button.onclick = () => revoke(context, result.items.find(x => x.id === button.dataset.sessionRevoke), result, endpoint));
        }
    };
})();
