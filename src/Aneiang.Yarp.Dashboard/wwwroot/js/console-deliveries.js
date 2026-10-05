/* Permission delivery management. Reuses the security page API and native dialogs. */
(function () {
    'use strict';
    const filters = { status: 'Failed', userId: '', page: 1, pageSize: 20 };
    let notice = '';
    const statuses = { Pending: (window.SecurityText?.literal('等待投递') ?? '等待投递'), Failed: (window.SecurityText?.literal('投递失败') ?? '投递失败'), Delivered: (window.SecurityText?.literal('接收端已确认') ?? '接收端已确认') };
    const blocked = { MissingPermission: (window.SecurityText?.literal('没有重新投递权限') ?? '没有重新投递权限'), NotFailed: (window.SecurityText?.literal('仅失败记录支持重试') ?? '仅失败记录支持重试'),
        InProgress: (window.SecurityText?.literal('正在投递，请稍后刷新') ?? '正在投递，请稍后刷新'), TargetNotConfigured: (window.SecurityText?.literal('接收端已从配置移除') ?? '接收端已从配置移除'), RetryLimit: (window.SecurityText?.literal('重试轮次已达上限') ?? '重试轮次已达上限') };
    function date(value) { return value ? new Date(value).toLocaleString(window.__dashboard?.CURRENT_LOCALE||'zh-CN', { hour12: false }) : '—'; }
    function failure(code) {
        if (!code) return '—';
        const reasons = { TargetNotConfigured: (window.SecurityText?.literal('接收端已从配置移除') ?? '接收端已从配置移除'), DeliveryTimeout: (window.SecurityText?.literal('接收端响应超时') ?? '接收端响应超时'),
            HttpRequestException: (window.SecurityText?.literal('网络连接或接收端响应失败') ?? '网络连接或接收端响应失败'), InvalidOperationException: (window.SecurityText?.literal('通知配置或服务凭据不可用') ?? '通知配置或服务凭据不可用'),
            Http401: (window.SecurityText?.literal('接收端认证失败（401）') ?? '接收端认证失败（401）'), Http403: (window.SecurityText?.literal('接收端拒绝访问（403）') ?? '接收端拒绝访问（403）'), Http429: (window.SecurityText?.literal('接收端请求过多（429）') ?? '接收端请求过多（429）'),
            Http500: (window.SecurityText?.literal('接收端内部错误（500）') ?? '接收端内部错误（500）'), Http502: (window.SecurityText?.literal('接收端网关错误（502）') ?? '接收端网关错误（502）'), Http503: (window.SecurityText?.literal('接收端暂不可用（503）') ?? '接收端暂不可用（503）'),
            Http504: (window.SecurityText?.literal('接收端网关超时（504）') ?? '接收端网关超时（504）'), UnknownFailure: (window.SecurityText?.literal('投递失败，请按记录编号查询服务日志') ?? '投递失败，请按记录编号查询服务日志') };
        return reasons[code] || (/^Http\d{3}$/.test(code) ? (window.SecurityText?.literal('接收端返回 HTTP ') ?? '接收端返回 HTTP ') + code.slice(4) : (window.SecurityText?.literal('投递失败（') ?? '投递失败（') + code + '）');
    }
    async function showDetail(item, context, trigger) {
        trigger.disabled = true;
        try {
            const result = await context.api('/permission-deliveries/' + encodeURIComponent(item.id));
            if (!context.isCurrent()) return;
            const row = result.delivery;
            const lines = [(window.SecurityText?.literal('记录编号：') ?? '记录编号：') + row.id, (window.SecurityText?.literal('用户 ID：') ?? '用户 ID：') + row.userId, (window.SecurityText?.literal('权限版本：') ?? '权限版本：') + row.version,
                (window.SecurityText?.literal('接收端：') ?? '接收端：') + row.target, (window.SecurityText?.literal('状态：') ?? '状态：') + (row.isProcessing ? (window.SecurityText?.literal('投递中') ?? '投递中') : statuses[row.status] || row.status),
                (window.SecurityText?.literal('当前轮次尝试次数：') ?? '当前轮次尝试次数：') + row.attempts, (window.SecurityText?.literal('手动重试轮次：') ?? '手动重试轮次：') + row.retryCount,
                (window.SecurityText?.literal('最近失败：') ?? '最近失败：') + failure(row.lastError), (window.SecurityText?.literal('创建时间：') ?? '创建时间：') + date(row.createdAt),
                (window.SecurityText?.literal('接收确认时间：') ?? '接收确认时间：') + date(row.deliveredAt), '',
                (window.SecurityText?.literal('人工重试记录（最近 ') ?? '人工重试记录（最近 ') + result.retries.length + (window.SecurityText?.literal(' / 共 ') ?? ' / 共 ') + result.totalRetries + (window.SecurityText?.literal(' 条）') ?? ' 条）')];
            result.retries.forEach(entry => lines.push(date(entry.requestedAt) + (window.SecurityText?.literal(' · 操作者 ') ?? ' · 操作者 ') + entry.requestedBy,
                (window.SecurityText?.literal('原因：') ?? '原因：') + entry.reason, (window.SecurityText?.literal('此前尝试：') ?? '此前尝试：') + entry.previousAttempts + (window.SecurityText?.literal(' 次；') ?? ' 次；') + failure(entry.previousError), ''));
            if (!result.retries.length) lines.push((window.SecurityText?.literal('暂无人工重试。') ?? '暂无人工重试。'));
            context.alertDialog((window.SecurityText?.literal('投递记录详情') ?? '投递记录详情'), lines.join('\n'));
        } catch (error) { if (context.isCurrent()) document.getElementById('error').textContent = error.message; }
        finally { trigger.disabled = false; }
    }
    function retry(item, context) {
        let requestId = crypto.randomUUID();
        let submittedReason = null;
        context.formDialog((window.SecurityText?.literal('重新投递失败通知') ?? '重新投递失败通知'), [{ key: 'reason', label: (window.SecurityText?.literal('重试原因') ?? '重试原因'), required: true, maxLength: 500,
            placeholder: (window.SecurityText?.literal('说明已修复的问题，不要填写密码或密钥') ?? '说明已修复的问题，不要填写密码或密钥') }], async values => {
            if (submittedReason !== null && submittedReason !== values.reason) requestId = crypto.randomUUID();
            submittedReason = values.reason;
            const result = await context.api('/permission-deliveries/' + encodeURIComponent(item.id) + '/retry', {
                method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ requestId, expectedRetryCount: item.retryCount, reason: values.reason })
            });
            notice = result.alreadyAccepted ? (window.SecurityText?.literal('该重试请求已受理，未重复排队。请刷新查看后续投递结果。') ?? '该重试请求已受理，未重复排队。请刷新查看后续投递结果。')
                : (window.SecurityText?.literal('已安排重新投递。接收端确认后会更新状态，这不等于业务撤权已完成验收。') ?? '已安排重新投递。接收端确认后会更新状态，这不等于业务撤权已完成验收。');
            if (context.isCurrent()) await context.reload();
        });
        document.getElementById('formDialogHint').textContent = (window.SecurityText?.literal('用户 ') ?? '用户 ') + item.userId + (window.SecurityText?.literal(' · 权限版本 ') ?? ' · 权限版本 ') + item.version
            + (window.SecurityText?.literal(' · 接收端 ') ?? ' · 接收端 ') + item.target + (window.SecurityText?.literal('。此操作仅重发原通知，不修改用户授权。') ?? '。此操作仅重发原通知，不修改用户授权。');
    }
    window.SecurityDeliveries = {
        render: async function (context) {
            const query = new URLSearchParams({ page: String(filters.page), pageSize: String(filters.pageSize) });
            if (filters.status) query.set('status', filters.status);
            if (filters.userId) query.set('userId', filters.userId);
            const result = await context.api('/permission-deliveries?' + query);
            if (!context.isCurrent()) return;
            const pages = Math.max(1, Math.ceil(result.total / filters.pageSize));
            if (filters.page > pages) { filters.page = pages; await context.reload(); return; }
            const esc = context.esc;
            const rows = result.items.map(item => '<tr><td><strong>' + esc(item.userId) + (window.SecurityText?.literal('</strong><br><small>版本 ') ?? '</strong><br><small>版本 ') + esc(item.version)
                + ' · <span title="' + esc(item.id) + '">' + esc(item.id.slice(0, 8)) + '…</span></small></td>'
                + '<td class="delivery-target">' + esc(item.target) + (item.targetConfigured ? '' : (window.SecurityText?.literal('<br><span class="error">已移出配置</span>') ?? '<br><span class="error">已移出配置</span>')) + '</td>'
                + '<td><span class="badge' + (item.status === 'Failed' ? ' off' : '') + '">' + esc(item.isProcessing ? (window.SecurityText?.literal('投递中') ?? '投递中') : statuses[item.status] || item.status) + '</span></td>'
                + '<td>' + esc(item.attempts) + (window.SecurityText?.literal('<br><small>手动重试 ') ?? '<br><small>手动重试 ') + esc(item.retryCount) + (window.SecurityText?.literal(' 轮</small></td>') ?? ' 轮</small></td>')
                + '<td class="delivery-failure">' + esc(failure(item.lastError)) + '</td>'
                + '<td>' + esc(date(item.createdAt)) + '<br><small>' + (item.status === 'Delivered' ? (window.SecurityText?.literal('确认 ') ?? '确认 ') + esc(date(item.deliveredAt))
                    : item.status === 'Pending' ? (window.SecurityText?.literal('下次 ') ?? '下次 ') + esc(date(item.nextAttemptAt)) : (window.SecurityText?.literal('等待人工处理') ?? '等待人工处理')) + '</small></td>'
                + '<td><div class="delivery-row-actions"><button type="button" class="secondary" data-delivery-detail="' + esc(item.id) + (window.SecurityText?.literal('">详情</button>') ?? '">详情</button>')
                + (item.canRetry ? '<button type="button" class="secondary" data-delivery-retry="' + esc(item.id) + (window.SecurityText?.literal('">重新投递</button>') ?? '">重新投递</button>')
                    : '<small class="muted">' + esc(blocked[item.retryBlockedReason] || (window.SecurityText?.literal('不可重试') ?? '不可重试')) + '</small>') + '</div></td></tr>');
            document.getElementById('content').innerHTML = (window.SecurityText?.literal('<section id="delivery-panel" aria-label="权限通知投递管理">') ?? '<section id="delivery-panel" aria-label="权限通知投递管理">')
                + (window.SecurityText?.literal('<p class="muted">查看权限变更通知是否到达接收端。只有失败记录可以重新投递；接收确认不代表业务系统已完成撤权验证。</p>') ?? '<p class="muted">查看权限变更通知是否到达接收端。只有失败记录可以重新投递；接收确认不代表业务系统已完成撤权验证。</p>')
                + '<div class="delivery-notice" role="status" aria-live="polite">' + esc(notice) + '</div>'
                + (window.SecurityText?.literal('<dl class="delivery-summary"><div><dt>等待投递</dt><dd>') ?? '<dl class="delivery-summary"><div><dt>等待投递</dt><dd>') + esc(result.summary.pending) + '</dd></div>'
                + (window.SecurityText?.literal('<div><dt>投递失败</dt><dd>') ?? '<div><dt>投递失败</dt><dd>') + esc(result.summary.failed) + (window.SecurityText?.literal('</dd></div><div><dt>接收端已确认</dt><dd>') ?? '</dd></div><div><dt>接收端已确认</dt><dd>') + esc(result.summary.delivered) + '</dd></div></dl>'
                + (window.SecurityText?.literal('<p class="muted small">统计按当前用户条件计算，包含全部状态。最早等待记录：') ?? '<p class="muted small">统计按当前用户条件计算，包含全部状态。最早等待记录：') + esc(date(result.summary.oldestPendingAt)) + '</p>'
                + (window.SecurityText?.literal('<form id="delivery-filter-form" class="delivery-filters"><div class="delivery-filter-field"><label for="delivery-status">投递状态</label><select class="form-input" id="delivery-status">') ?? '<form id="delivery-filter-form" class="delivery-filters"><div class="delivery-filter-field"><label for="delivery-status">投递状态</label><select class="form-input" id="delivery-status">')
                + [['Failed', (window.SecurityText?.literal('投递失败') ?? '投递失败')], ['Pending', (window.SecurityText?.literal('等待投递') ?? '等待投递')], ['Delivered', (window.SecurityText?.literal('接收端已确认') ?? '接收端已确认')], ['', (window.SecurityText?.literal('全部状态') ?? '全部状态')]].map(([value, label]) => '<option value="' + value + '"' + (filters.status === value ? ' selected' : '') + '>' + label + '</option>').join('')
                + (window.SecurityText?.literal('</select></div><div class="delivery-filter-field"><label for="delivery-user">用户 ID</label><input class="form-input" id="delivery-user" maxlength="36" value="') ?? '</select></div><div class="delivery-filter-field"><label for="delivery-user">用户 ID</label><input class="form-input" id="delivery-user" maxlength="36" value="') + esc(filters.userId) + (window.SecurityText?.literal('" placeholder="按完整用户 ID 查询" autocomplete="off"></div>') ?? '" placeholder="按完整用户 ID 查询" autocomplete="off"></div>')
                + (window.SecurityText?.literal('<button class="secondary" type="submit">查询</button><button class="secondary" id="delivery-clear" type="button">清除筛选</button></form>') ?? '<button class="secondary" type="submit">查询</button><button class="secondary" id="delivery-clear" type="button">清除筛选</button></form>')
                + '<div class="delivery-table">' + (rows.length ? context.table([(window.SecurityText?.literal('用户 / 版本') ?? '用户 / 版本'), (window.SecurityText?.literal('接收端') ?? '接收端'), (window.SecurityText?.literal('状态') ?? '状态'), (window.SecurityText?.literal('尝试次数') ?? '尝试次数'), (window.SecurityText?.literal('最近失败') ?? '最近失败'), (window.SecurityText?.literal('时间') ?? '时间'), (window.SecurityText?.literal('操作') ?? '操作')], rows)
                    : (window.SecurityText?.literal('<p class="delivery-empty">当前条件下没有投递记录。可调整状态或清除筛选后查看。</p>') ?? '<p class="delivery-empty">当前条件下没有投递记录。可调整状态或清除筛选后查看。</p>')) + '</div>'
                + '<div class="delivery-pagination"><button class="secondary" id="delivery-prev" type="button"' + (filters.page <= 1 ? ' disabled' : '') + (window.SecurityText?.literal('>上一页</button>') ?? '>上一页</button>')
                + (window.SecurityText?.literal('<span role="status" aria-live="polite">第 ') ?? '<span role="status" aria-live="polite">第 ') + result.page + ' / ' + pages + (window.SecurityText?.literal(' 页 · 共 ') ?? ' 页 · 共 ') + result.total + (window.SecurityText?.literal(' 条</span>') ?? ' 条</span>')
                + '<button class="secondary" id="delivery-next" type="button"' + (filters.page >= pages ? ' disabled' : '') + (window.SecurityText?.literal('>下一页</button></div></section>') ?? '>下一页</button></div></section>');
            document.getElementById('summary').textContent = (window.SecurityText?.literal('当前显示 ') ?? '当前显示 ') + result.items.length + (window.SecurityText?.literal(' 条 / 共 ') ?? ' 条 / 共 ') + result.total + (window.SecurityText?.literal(' 条') ?? ' 条');
            document.getElementById('delivery-filter-form').addEventListener('submit', event => {
                event.preventDefault();
                filters.status = document.getElementById('delivery-status').value;
                filters.userId = document.getElementById('delivery-user').value.trim();
                filters.page = 1; notice = ''; context.reload();
            });
            document.getElementById('delivery-clear').addEventListener('click', () => {
                filters.status = ''; filters.userId = ''; filters.page = 1; notice = ''; context.reload();
            });
            document.getElementById('delivery-prev').addEventListener('click', () => { if (filters.page > 1) { filters.page--; context.reload(); } });
            document.getElementById('delivery-next').addEventListener('click', () => { if (filters.page < pages) { filters.page++; context.reload(); } });
            const byId = new Map(result.items.map(item => [item.id, item]));
            document.querySelectorAll('[data-delivery-detail]').forEach(button => button.addEventListener('click', () => showDetail(byId.get(button.dataset.deliveryDetail), context, button)));
            document.querySelectorAll('[data-delivery-retry]').forEach(button => button.addEventListener('click', () => retry(byId.get(button.dataset.deliveryRetry), context)));
        }
    };
})();