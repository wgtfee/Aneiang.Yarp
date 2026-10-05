(function () {
    'use strict';
    const state = new Map();
    const pages = new Set(['systems', 'applications', 'clients', 'reconciliation', 'roles', 'audit', 'migrations','resources']);
    const endpoints = { systems: '/registry/systems', applications: '/registry/applications', clients: '/registry/clients', reconciliation: '/registry/clients/reconciliation', resources:'/v2/resources', roles: '/v2/roles', audit: '/v2/audit', migrations: '/identity-links/' };
    const permissions = { systems: 'Platform.System', applications: 'Platform.System', clients: 'Platform.Client', reconciliation: 'Platform.Client', resources:'Platform.System', roles: 'Platform.Role', audit: 'Platform.Audit', migrations: 'Platform.User' };
    const json = value => ({ method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(value) });
    const bool = (key, label, value = true) => ({ key, label, value: String(value), options: [{ value: 'true', label: (window.SecurityText?.literal('启用') ?? '启用') }, { value: 'false', label: (window.SecurityText?.literal('停用') ?? '停用') }] });
    const select = (key, label, value, options) => ({ key, label, value, options });
    const split = value => value.split(/[\n,]/).map(x => x.trim()).filter(Boolean);
    let ctx;
    function error(failure) { document.getElementById('error').textContent = failure.message || (window.SecurityText?.literal('操作失败，请重试。') ?? '操作失败，请重试。'); }
    function editAllowed(view) { return ctx.can(permissions[view] + '.Edit'); }
    function request(path, value, method = 'POST') { return ctx.api(path, { ...json(value), method }); }
    function action(label, callback) { return { label, callback }; }
    function bindActions(host, actions) {
        host.querySelectorAll('[data-action]').forEach(button => button.onclick = () => Promise.resolve(actions[Number(button.dataset.action)].callback()).catch(error));
    }
    function actionsHtml(actions, list) {
        return list.map(item => { const id = actions.push(item) - 1; return '<button type="button" class="secondary" data-action="' + id + '">' + ctx.esc(item.label) + '</button>'; }).join(' ');
    }
    async function options(path, key, label) {
        // Fetch all pages without assuming a single page contains every selectable record.
        const result = []; let page = 1, count;
        do { const batch = await ctx.api(path + '?page=' + page + '&pageSize=100&enabled=true'); count = batch.total; result.push(...batch.items); page++; } while (result.length < count);
        return result.map(item => ({ value: item[key], label: label(item) }));
    }
    function form(title, fields, save) { ctx.formDialog(title, fields, save); }
    async function systemForm(row) {
        form(row ? (window.SecurityText?.literal('编辑系统') ?? '编辑系统') : (window.SecurityText?.literal('注册系统') ?? '注册系统'), [
            { key: 'code', label: (window.SecurityText?.literal('系统编码') ?? '系统编码'), required: true, maxLength: 50, value: row?.code, readOnly: !!row },
            { key: 'name', label: (window.SecurityText?.literal('名称') ?? '名称'), required: true, maxLength: 200, value: row?.name },
            { key: 'description', label: (window.SecurityText?.literal('说明') ?? '说明'), maxLength: 500, value: row?.description }, bool('enabled', (window.SecurityText?.literal('状态') ?? '状态'), row?.enabled ?? true)
        ], async values => { await request('/registry/systems' + (row ? '/' + encodeURIComponent(row.code) : ''), { ...values, enabled: values.enabled === 'true' }, row ? 'PUT' : 'POST'); await ctx.reload(); });
    }
    async function applicationForm(row) {
        const systems = await options('/registry/systems', 'code', x => x.name + ' (' + x.code + ')');
        if (!systems.length) throw new Error((window.SecurityText?.literal('请先注册并启用系统。') ?? '请先注册并启用系统。'));
        form(row ? (window.SecurityText?.literal('编辑应用') ?? '编辑应用') : (window.SecurityText?.literal('登记应用') ?? '登记应用'), [
            { key: 'code', label: (window.SecurityText?.literal('应用编码') ?? '应用编码'), required: true, maxLength: 100, value: row?.code, readOnly: !!row },
            select('systemCode', (window.SecurityText?.literal('所属系统') ?? '所属系统'), row?.systemCode, systems),
            { key: 'name', label: (window.SecurityText?.literal('名称') ?? '名称'), required: true, maxLength: 200, value: row?.name },
            select('kind', (window.SecurityText?.literal('应用形态') ?? '应用形态'), row?.kind || 'Web', ['Web', 'Desktop', 'Mobile', 'Service'].map(x => ({ value: x, label: x }))),
            { key: 'entryUrl', label: (window.SecurityText?.literal('入口地址') ?? '入口地址'), maxLength: 1000, value: row?.entryUrl },
            { key: 'environment', label: (window.SecurityText?.literal('部署环境') ?? '部署环境'), required: true, maxLength: 50, value: row?.environment || 'Production' },
            { key: 'owner', label: (window.SecurityText?.literal('负责人') ?? '负责人'), required: true, maxLength: 200, value: row?.owner }, bool('enabled', (window.SecurityText?.literal('状态') ?? '状态'), row?.enabled ?? true)
        ], async values => { await request('/registry/applications' + (row ? '/' + row.id : ''), { ...values, entryUrl: values.entryUrl || null, enabled: values.enabled === 'true', expectedRevision: row?.revision || 0 }, row ? 'PUT' : 'POST'); await ctx.reload(); });
    }
    async function clientForm(row) {
        const [apps, systems, detail] = await Promise.all([
            options('/registry/applications', 'id', x => x.name + ' (' + x.code + ')'), options('/registry/systems', 'code', x => x.name + ' (' + x.code + ')'),
            row ? ctx.api('/registry/clients/' + encodeURIComponent(row.clientId)) : Promise.resolve(null)
        ]);
        if (detail && detail.protocolState !== 'Present') throw new Error((window.SecurityText?.literal('Client 协议记录缺失，请先打开对账页。') ?? 'Client 协议记录缺失，请先打开对账页。'));
        form(row ? (window.SecurityText?.literal('编辑 Client') ?? '编辑 Client') : (window.SecurityText?.literal('注册 Client') ?? '注册 Client'), [
            { key: 'clientId', label: 'Client ID', required: true, maxLength: 100, value: row?.clientId, readOnly: !!row },
            { key: 'displayName', label: (window.SecurityText?.literal('名称') ?? '名称'), required: true, maxLength: 200, value: row?.displayName },
            select('clientType', (window.SecurityText?.literal('凭据类型') ?? '凭据类型'), row?.clientType || 'Public', ['Public', 'Confidential'].map(x => ({ value: x, label: x }))),
            select('applicationId', (window.SecurityText?.literal('所属应用') ?? '所属应用'), row?.applicationId || '', [{ value: '', label: (window.SecurityText?.literal('无（仅已有 Client 或通知器）') ?? '无（仅已有 Client 或通知器）') }, ...apps]),
            select('purpose', (window.SecurityText?.literal('用途') ?? '用途'), row?.purpose || 'Interactive', ['Interactive', 'ResourceSync', 'Service', 'Notifier'].map(x => ({ value: x, label: x }))),
            { key: 'owner', label: (window.SecurityText?.literal('负责人') ?? '负责人'), required: true, maxLength: 200, value: row?.owner },
            { key: 'redirectUris', label: (window.SecurityText?.literal('登录回调（每行一个）') ?? '登录回调（每行一个）'), type: 'textarea', maxLength: 1000, value: detail?.redirectUris.join('\n') || '' },
            { key: 'postLogoutRedirectUris', label: (window.SecurityText?.literal('退出回调（每行一个）') ?? '退出回调（每行一个）'), type: 'textarea', maxLength: 1000, value: detail?.postLogoutRedirectUris.join('\n') || '' },
            { key: 'scopes', label: (window.SecurityText?.literal('Scopes（每行一个）') ?? 'Scopes（每行一个）'), type: 'textarea', required: true, maxLength: 1000, value: detail?.scopes.join('\n') || 'openid\nprofile\nindustrial-platform' },
            select('resourceSystemCode', (window.SecurityText?.literal('资源同步系统') ?? '资源同步系统'), row?.resourceSystemCode || '', [{ value: '', label: (window.SecurityText?.literal('无资源同步权限') ?? '无资源同步权限') }, ...systems]), bool('enabled', (window.SecurityText?.literal('状态') ?? '状态'), row?.enabled ?? true)
        ], async values => {
            const result = await request('/registry/clients' + (row ? '/' + encodeURIComponent(row.clientId) : ''), {
                ...values, applicationId: values.applicationId || null, resourceSystemCode: values.resourceSystemCode || null,
                enabled: values.enabled === 'true', redirectUris: split(values.redirectUris), postLogoutRedirectUris: split(values.postLogoutRedirectUris), scopes: split(values.scopes), expectedRevision: row?.revision || 0
            }, row ? 'PUT' : 'POST');
            await ctx.reload();
            if (result.secret) showSecret(result.client.registration.clientId, result.secret, result.secretExpiresAt);
        });
        document.getElementById('formDialogHint').textContent = (window.SecurityText?.literal('公开 Client 使用 PKCE；机器 Client 不配置交互回调。修改归属或停用会影响后续授权。') ?? '公开 Client 使用 PKCE；机器 Client 不配置交互回调。修改归属或停用会影响后续授权。');
    }
    function showSecret(id, secret, expires) {
        ctx.alertDialog((window.SecurityText?.literal('请保存一次性密钥') ?? '请保存一次性密钥'), 'Client: ' + id + (window.SecurityText?.literal('\n到期时间：') ?? '\n到期时间：') + expires + '\n\n' + secret + (window.SecurityText?.literal('\n\n关闭后无法再次读取；请放入部署环境的 Secret 配置。') ?? '\n\n关闭后无法再次读取；请放入部署环境的 Secret 配置。'));
        const dialog = document.getElementById('alertDialog');
        dialog.addEventListener('close', () => { document.getElementById('alertDialogMessage').textContent = ''; }, { once: true });
    }
    function rotate(row) {
        form((window.SecurityText?.literal('轮换 Client 密钥') ?? '轮换 Client 密钥'), [{ key: 'reason', label: (window.SecurityText?.literal('原因') ?? '原因'), required: true, maxLength: 500 }, { key: 'validDays', label: (window.SecurityText?.literal('有效天数（1–365）') ?? '有效天数（1–365）'), type: 'number', value: 180, required: true }], async values => {
            const result = await request('/registry/clients/' + encodeURIComponent(row.clientId) + '/rotate-secret', { reason: values.reason, validDays: Number(values.validDays), expectedRevision: row.revision });
            await ctx.reload(); showSecret(result.clientId, result.secret, result.expiresAt);
        });
        document.getElementById('formDialogHint').textContent = (window.SecurityText?.literal('轮换成功后旧密钥立即失效。已签发令牌受其有效期及当前会话/权限检查约束。') ?? '轮换成功后旧密钥立即失效。已签发令牌受其有效期及当前会话/权限检查约束。');
    }
    async function roleForm(row) {
        if (row) return form((window.SecurityText?.literal('编辑角色') ?? '编辑角色'), [{ key: 'name', label: (window.SecurityText?.literal('名称') ?? '名称'), required: true, maxLength: 200, value: row.name }, { key: 'description', label: (window.SecurityText?.literal('说明') ?? '说明'), maxLength: 500, value: row.description }, bool('enabled', (window.SecurityText?.literal('状态') ?? '状态'), row.enabled)], async values => {
            await request('/v2/roles/' + row.id, { ...values, enabled: values.enabled === 'true', expectedRevision: row.revision }, 'PUT'); await ctx.reload();
        });
        const [systems, apps] = await Promise.all([options('/registry/systems', 'code', x => x.name + ' (' + x.code + ')'), options('/registry/applications', 'id', x => x.name + ' (' + x.code + ')')]);
        form((window.SecurityText?.literal('新增作用域角色') ?? '新增作用域角色'), [{ key: 'code', label: (window.SecurityText?.literal('编码') ?? '编码'), required: true, maxLength: 100 }, { key: 'name', label: (window.SecurityText?.literal('名称') ?? '名称'), required: true, maxLength: 200 },
            select('scopeType', (window.SecurityText?.literal('作用域') ?? '作用域'), 'Platform', ['Platform', 'System', 'Application'].map(x => ({ value: x, label: x }))),
            select('systemCode', (window.SecurityText?.literal('系统') ?? '系统'), '', [{ value: '', label: (window.SecurityText?.literal('平台角色留空') ?? '平台角色留空') }, ...systems.filter(x => !['IAM', 'PLATFORM'].includes(x.value))]),
            select('applicationId', (window.SecurityText?.literal('应用') ?? '应用'), '', [{ value: '', label: (window.SecurityText?.literal('平台/系统角色留空') ?? '平台/系统角色留空') }, ...apps])
        ], async values => { await request('/roles', { ...values, systemCode: values.systemCode || null, applicationId: values.applicationId || null }); await ctx.reload(); });
    }
    async function linkForm(row, revoke = false) {
        const systems = row ? [] : await options('/registry/systems', 'code', x => x.name + ' (' + x.code + ')');
        form(revoke ? (window.SecurityText?.literal('撤销身份关联') ?? '撤销身份关联') : row ? (window.SecurityText?.literal('核对后重新绑定身份') ?? '核对后重新绑定身份') : (window.SecurityText?.literal('建立身份关联') ?? '建立身份关联'), [
            ...(!row ? [select('systemCode', (window.SecurityText?.literal('系统') ?? '系统'), '', systems), { key: 'externalSubject', label: (window.SecurityText?.literal('本地用户唯一标识') ?? '本地用户唯一标识'), required: true, maxLength: 100 }] : []),
            ...(!revoke ? [{ key: 'iamUserId', label: (window.SecurityText?.literal('目标 IAM 用户 ID') ?? '目标 IAM 用户 ID'), required: true, maxLength: 36 }] : []),
            { key: 'reason', label: (window.SecurityText?.literal('身份核对渠道与操作原因') ?? '身份核对渠道与操作原因'), required: true, maxLength: 500 }
        ], async values => { await request(row ? '/identity-links/' + encodeURIComponent(row.id) + (revoke ? '/revoke' : '/rebind') : '/identity-links/', { ...values, expectedRevision: row?.revision }); await ctx.reload(); });
        document.getElementById('formDialogHint').textContent = row ? (window.SecurityText?.literal('当前用户：') ?? '当前用户：') + row.iamUserId + (window.SecurityText?.literal('，本地标识：') ?? '，本地标识：') + row.externalSubject + (window.SecurityText?.literal('。旧关联、迁移绑定及影子映射会一并停用，系统准入仍独立管理。') ?? '。旧关联、迁移绑定及影子映射会一并停用，系统准入仍独立管理。') : (window.SecurityText?.literal('不会根据相同用户名自动合并身份；请核对稳定用户 ID。') ?? '不会根据相同用户名自动合并身份；请核对稳定用户 ID。');
    }
    async function render(context, view) {
        ctx = context;
        const query = state.get(view) || { page: 1, search: '', enabled: '' }; state.set(view, query);
        const params = new URLSearchParams({ page: query.page, pageSize: 25, search: query.search });
        if(view==='resources'&&query.systemCode)params.set('systemCode',query.systemCode);
        if(view==='audit')for(const key of ['traceId','actorId','from','to'])if(query[key])params.set(key,key==='from'||key==='to'?new Date(query[key]).toISOString():query[key]);
        if (query.enabled !== '' && view !== 'audit' && view !== 'migrations') params.set('enabled', query.enabled);
        const [batch,resourceSystems]=await Promise.all([ctx.api(endpoints[view]+'?'+params),view==='resources'?ctx.api('/systems'):Promise.resolve([])]);
        if (!ctx.isCurrent()) return;
        const actions = [], editable = editAllowed(view), rows = [], headers = [];
        let create;
        if (view === 'systems') {
            headers.push((window.SecurityText?.literal('系统编码') ?? '系统编码'), (window.SecurityText?.literal('名称') ?? '名称'), (window.SecurityText?.literal('状态') ?? '状态'), (window.SecurityText?.literal('资源版本') ?? '资源版本'), (window.SecurityText?.literal('操作') ?? '操作')); create = () => systemForm();
            for (const row of batch.items) rows.push([row.code, row.name, row.enabled ? (window.SecurityText?.literal('启用') ?? '启用') : (window.SecurityText?.literal('停用') ?? '停用'), row.resourceVersion || (window.SecurityText?.literal('未同步') ?? '未同步'), editable ? [action((window.SecurityText?.literal('编辑') ?? '编辑'), () => systemForm(row))] : []]);
        } else if (view === 'applications') {
            headers.push((window.SecurityText?.literal('应用编码') ?? '应用编码'), (window.SecurityText?.literal('名称') ?? '名称'), (window.SecurityText?.literal('系统') ?? '系统'), (window.SecurityText?.literal('形态') ?? '形态'), (window.SecurityText?.literal('环境') ?? '环境'), (window.SecurityText?.literal('负责人') ?? '负责人'), (window.SecurityText?.literal('状态') ?? '状态'), (window.SecurityText?.literal('操作') ?? '操作')); create = () => applicationForm();
            for (const row of batch.items) rows.push([row.code, row.name, row.systemCode, row.kind, row.environment, row.owner, row.enabled ? (window.SecurityText?.literal('启用') ?? '启用') : (window.SecurityText?.literal('停用') ?? '停用'), editable ? [action((window.SecurityText?.literal('编辑') ?? '编辑'), () => applicationForm(row))] : []]);
        } else if (view === 'migrations') {
            headers.push((window.SecurityText?.literal('系统 / 来源') ?? '系统 / 来源'), (window.SecurityText?.literal('本地身份') ?? '本地身份'), (window.SecurityText?.literal('IAM 用户 ID') ?? 'IAM 用户 ID'), (window.SecurityText?.literal('状态 / 版本') ?? '状态 / 版本'), (window.SecurityText?.literal('核对原因') ?? '核对原因'), (window.SecurityText?.literal('操作') ?? '操作')); create = () => linkForm();
            for (const row of batch.items) rows.push([row.systemCode + ' / ' + row.provider, row.externalSubject, row.iamUserId, row.status + ' / ' + row.revision, row.reason, editable && row.status === 'Active' ? [action((window.SecurityText?.literal('重新绑定') ?? '重新绑定'), () => linkForm(row)), action((window.SecurityText?.literal('撤销关联') ?? '撤销关联'), () => linkForm(row, true))] : []]);
        } else if (view === 'clients') {
            headers.push('Client ID', (window.SecurityText?.literal('名称') ?? '名称'), (window.SecurityText?.literal('类型 / 用途') ?? '类型 / 用途'), (window.SecurityText?.literal('同步系统') ?? '同步系统'), (window.SecurityText?.literal('到期时间') ?? '到期时间'), (window.SecurityText?.literal('状态') ?? '状态'), (window.SecurityText?.literal('操作') ?? '操作')); create = () => clientForm();
            for (const row of batch.items) rows.push([row.clientId, row.displayName, row.clientType + ' / ' + row.purpose, row.resourceSystemCode || (window.SecurityText?.literal('无') ?? '无'), row.secretExpiresAt || (window.SecurityText?.literal('无 Secret 到期设置') ?? '无 Secret 到期设置'), row.enabled ? (window.SecurityText?.literal('启用') ?? '启用') : (window.SecurityText?.literal('停用') ?? '停用'), editable ? [action((window.SecurityText?.literal('编辑') ?? '编辑'), () => clientForm(row)), ...(row.clientType === 'Confidential' ? [action((window.SecurityText?.literal('轮换密钥') ?? '轮换密钥'), () => rotate(row))] : [])] : []]);
        } else if (view === 'roles') {
            headers.push((window.SecurityText?.literal('角色编码') ?? '角色编码'), (window.SecurityText?.literal('名称') ?? '名称'), (window.SecurityText?.literal('作用域') ?? '作用域'), (window.SecurityText?.literal('归属') ?? '归属'), (window.SecurityText?.literal('状态') ?? '状态'), (window.SecurityText?.literal('操作') ?? '操作')); create = () => roleForm();
            for (const row of batch.items) rows.push([row.code, row.name, row.scopeType, row.applicationId || row.systemCode || (window.SecurityText?.literal('平台') ?? '平台'), row.enabled ? (window.SecurityText?.literal('启用') ?? '启用') : (window.SecurityText?.literal('停用') ?? '停用'), editable ? [action((window.SecurityText?.literal('编辑') ?? '编辑'), () => roleForm(row)), action((window.SecurityText?.literal('权限配置') ?? '权限配置'), () => ctx.openRolePermissions(row))] : []]);
        } else if(view==='resources'){
            headers.push((window.SecurityText?.literal('系统') ?? '系统'),(window.SecurityText?.literal('资源编码') ?? '资源编码'),(window.SecurityText?.literal('名称') ?? '名称'),(window.SecurityText?.literal('类型') ?? '类型'),(window.SecurityText?.literal('API / 路由') ?? 'API / 路由'),'Method',(window.SecurityText?.literal('父资源') ?? '父资源'),(window.SecurityText?.literal('版本') ?? '版本'),(window.SecurityText?.literal('状态') ?? '状态'),(window.SecurityText?.literal('操作') ?? '操作'));
            for(const row of batch.items)rows.push([row.systemCode,row.code,row.name,row.type,row.apiPath||row.route||'—',row.httpMethod||'—',row.parentCode||'—',row.version||(window.SecurityText?.literal('未同步') ?? '未同步'),row.deprecated?(window.SecurityText?.literal('已废弃') ?? '已废弃'):row.enabled?(window.SecurityText?.literal('启用') ?? '启用'):(window.SecurityText?.literal('停用') ?? '停用'),[]]);
        } else if (view === 'reconciliation') {
            headers.push('Client ID', (window.SecurityText?.literal('对账状态') ?? '对账状态'), (window.SecurityText?.literal('镜像状态') ?? '镜像状态'), (window.SecurityText?.literal('操作') ?? '操作'));
            for (const row of batch.items) rows.push([row.clientId, row.state, row.enabled ? (window.SecurityText?.literal('启用') ?? '启用') : (window.SecurityText?.literal('停用') ?? '停用'), editable && row.state === 'MissingMirror' ? [action((window.SecurityText?.literal('恢复为停用镜像') ?? '恢复为停用镜像'), () => form((window.SecurityText?.literal('恢复缺失镜像') ?? '恢复缺失镜像'), [{ key: 'reason', label: (window.SecurityText?.literal('核对原因') ?? '核对原因'), required: true, maxLength: 500 }], async values => { await request('/registry/clients/' + encodeURIComponent(row.clientId) + '/repair-mirror', values); await ctx.reload(); }))] : []]);
        } else {
            headers.push((window.SecurityText?.literal('时间') ?? '时间'), (window.SecurityText?.literal('动作') ?? '动作'), (window.SecurityText?.literal('对象') ?? '对象'), (window.SecurityText?.literal('操作者') ?? '操作者'), 'TraceId', (window.SecurityText?.literal('详情') ?? '详情'));
            for (const row of batch.items) rows.push([row.createdAt, row.action, row.objectType + ' / ' + row.objectId, row.operatorUserId, row.traceId, [action((window.SecurityText?.literal('查看详情') ?? '查看详情'), () => ctx.alertDialog((window.SecurityText?.literal('审计详情') ?? '审计详情'), JSON.stringify({ before: row.beforeJson, after: row.afterJson, traceId: row.traceId }, null, 2)))]]);
        }
        const body = rows.map(row => '<tr>' + row.map((value, index) => '<td>' + (index === row.length - 1 ? actionsHtml(actions, value) : ctx.esc(value)) + '</td>').join('') + '</tr>');
        let listing='<div class="console-table-scroll" tabindex="0" role="region" aria-label="'+ctx.esc(view)+(window.SecurityText?.literal('数据表">') ?? '数据表">')+ctx.table(headers,body)+'</div>';
        if(view==='roles')listing='<div class="registry-role-list">'+batch.items.map(row=>'<article class="registry-role-card"><h3>'+ctx.esc(row.name)+'</h3><code>'+ctx.esc(row.code)+'</code><p>'+ctx.esc(row.description||(window.SecurityText?.literal('暂无说明') ?? '暂无说明'))+(window.SecurityText?.literal('</p><p class="muted">作用域：') ?? '</p><p class="muted">作用域：')+ctx.esc(row.scopeType)+' · '+ctx.esc(row.applicationId||row.systemCode||(window.SecurityText?.literal('平台') ?? '平台'))+' · '+(row.enabled?(window.SecurityText?.literal('启用') ?? '启用'):(window.SecurityText?.literal('停用') ?? '停用'))+'</p><div class="toolbar">'+actionsHtml(actions,editable?[action((window.SecurityText?.literal('编辑') ?? '编辑'),()=>roleForm(row)),action((window.SecurityText?.literal('权限配置') ?? '权限配置'),()=>ctx.openRolePermissions(row))]:[])+'</div></article>').join('')+'</div>';
        if(view==='resources'){
            const selected=resourceSystems.find(item=>item.code===query.systemCode);
            const catalog=(window.SecurityText?.literal('<nav class="resource-catalog" aria-label="系统资源目录"><button type="button" class="secondary" data-resource-system="" aria-pressed="') ?? '<nav class="resource-catalog" aria-label="系统资源目录"><button type="button" class="secondary" data-resource-system="" aria-pressed="')+(!query.systemCode)+(window.SecurityText?.literal('">全部系统</button>') ?? '">全部系统</button>')+resourceSystems.map(item=>'<button type="button" class="secondary" data-resource-system="'+ctx.esc(item.code)+'" aria-pressed="'+(query.systemCode===item.code)+'"><strong>'+ctx.esc(item.name||item.code)+'</strong><small>'+ctx.esc(item.code)+' · '+(item.enabled?(window.SecurityText?.literal('启用') ?? '启用'):(window.SecurityText?.literal('停用') ?? '停用'))+'</small></button>').join('')+'</nav>';
            const metadata=selected?(window.SecurityText?.literal('<dl class="resource-manifest"><dt>资源版本</dt><dd>') ?? '<dl class="resource-manifest"><dt>资源版本</dt><dd>')+ctx.esc(selected.resourceVersion||(window.SecurityText?.literal('未同步') ?? '未同步'))+'</dd><dt>Manifest Hash</dt><dd><code>'+ctx.esc(selected.manifestHash||(window.SecurityText?.literal('未同步') ?? '未同步'))+(window.SecurityText?.literal('</code></dd><dt>系统记录更新时间</dt><dd>') ?? '</code></dd><dt>系统记录更新时间</dt><dd>')+ctx.esc(selected.updatedAt||(window.SecurityText?.literal('暂不可用') ?? '暂不可用'))+'</dd></dl>':(window.SecurityText?.literal('<p class="muted">选择左侧系统查看资源版本与 Manifest Hash。表格包含历史废弃资源；废弃和停用资源不参与有效授权。</p>') ?? '<p class="muted">选择左侧系统查看资源版本与 Manifest Hash。表格包含历史废弃资源；废弃和停用资源不参与有效授权。</p>');
            listing='<div class="resource-workspace">'+catalog+'<section class="resource-directory">'+metadata+listing+'</section></div>';
        }
        const host = document.getElementById('content');
        host.innerHTML = (window.SecurityText?.literal('<form class="registry-filters"><label>搜索<input id="registrySearch" class="form-input" value="') ?? '<form class="registry-filters"><label>搜索<input id="registrySearch" class="form-input" value="') + ctx.esc(query.search) + '" maxlength="200" /></label>' +
            (view !== 'audit' && view !== 'migrations' ? (window.SecurityText?.literal('<label>状态<select id="registryStatus" class="form-input"><option value="">全部</option><option value="true">启用</option><option value="false">停用</option></select></label>') ?? '<label>状态<select id="registryStatus" class="form-input"><option value="">全部</option><option value="true">启用</option><option value="false">停用</option></select></label>') : '') +
            (view==='resources'?(window.SecurityText?.literal('<label>系统编码<input id="resourceSystem" class="form-input" maxlength="50" value="') ?? '<label>系统编码<input id="resourceSystem" class="form-input" maxlength="50" value="')+ctx.esc(query.systemCode||'')+'"></label>':'')+
            (view==='audit'?'<label>TraceId<input id="audit-traceId" class="form-input" maxlength="100" value="'+ctx.esc(query.traceId||'')+(window.SecurityText?.literal('"></label><label>操作者 ID<input id="audit-actorId" class="form-input" maxlength="36" value="') ?? '"></label><label>操作者 ID<input id="audit-actorId" class="form-input" maxlength="36" value="')+ctx.esc(query.actorId||'')+(window.SecurityText?.literal('"></label><label>开始时间<input id="audit-from" class="form-input" type="datetime-local" value="') ?? '"></label><label>开始时间<input id="audit-from" class="form-input" type="datetime-local" value="')+ctx.esc(query.from||'')+(window.SecurityText?.literal('"></label><label>结束时间<input id="audit-to" class="form-input" type="datetime-local" value="') ?? '"></label><label>结束时间<input id="audit-to" class="form-input" type="datetime-local" value="')+ctx.esc(query.to||'')+'"></label>':'') + (window.SecurityText?.literal('<button type="submit" class="secondary">查询</button>') ?? '<button type="submit" class="secondary">查询</button>') + (editable && create ? '<button id="registryCreate" type="button" class="primary">' + ({ systems: (window.SecurityText?.literal('注册系统') ?? '注册系统'), applications: (window.SecurityText?.literal('登记应用') ?? '登记应用'), clients: (window.SecurityText?.literal('注册 Client') ?? '注册 Client'), roles: (window.SecurityText?.literal('新增角色') ?? '新增角色'), migrations: (window.SecurityText?.literal('建立关联') ?? '建立关联') }[view]) + '</button>' : '') + '</form>' +
            listing +
            (window.SecurityText?.literal('<nav class="registry-pagination" aria-label="分页"><button id="registryPrev" class="secondary" ') ?? '<nav class="registry-pagination" aria-label="分页"><button id="registryPrev" class="secondary" ') + (query.page <= 1 ? 'disabled' : '') + (window.SecurityText?.literal('>上一页</button><span>第 ') ?? '>上一页</button><span>第 ') + batch.page + (window.SecurityText?.literal(' 页 · 共 ') ?? ' 页 · 共 ') + batch.total + (window.SecurityText?.literal(' 条</span><button id="registryNext" class="secondary" ') ?? ' 条</span><button id="registryNext" class="secondary" ') + (batch.page * batch.pageSize >= batch.total ? 'disabled' : '') + (window.SecurityText?.literal('>下一页</button></nav>') ?? '>下一页</button></nav>');
        if (view !== 'audit' && view !== 'migrations') document.getElementById('registryStatus').value = query.enabled;
        host.querySelector('form').onsubmit = event => { event.preventDefault(); query.search = document.getElementById('registrySearch').value.trim(); query.enabled = document.getElementById('registryStatus')?.value || ''; if(view==='resources')query.systemCode=document.getElementById('resourceSystem').value.trim();if(view==='audit'){for(const key of ['traceId','actorId','from','to'])query[key]=document.getElementById('audit-'+key).value.trim();if(query.from&&query.to&&query.from>query.to){error(new Error((window.SecurityText?.literal('结束时间不能早于开始时间。') ?? '结束时间不能早于开始时间。')));return;}} query.page = 1; ctx.reload(); };
        if (create && editable) document.getElementById('registryCreate').onclick = () => Promise.resolve(create()).catch(error);
        document.getElementById('registryPrev').onclick = () => { query.page--; ctx.reload(); };
        document.getElementById('registryNext').onclick = () => { query.page++; ctx.reload(); };
        host.querySelectorAll('[data-resource-system]').forEach(button=>button.onclick=()=>{query.systemCode=button.dataset.resourceSystem;query.page=1;ctx.reload();});
        bindActions(host, actions); document.getElementById('summary').textContent = batch.total + (window.SecurityText?.literal(' 条记录') ?? ' 条记录');
    }
    window.SecurityRegistry = { handles: view => pages.has(view), render };
}());
