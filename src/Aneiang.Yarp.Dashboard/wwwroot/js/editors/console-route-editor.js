(function () {
    'use strict';
    const clone = value => JSON.parse(JSON.stringify(value));
    const en = () => window.__dashboard?.CURRENT_LOCALE === 'en-US';
    const label = (zh, english) => en() ? english : zh;
    function node(tag, text, className) { const element = document.createElement(tag); if (text != null) element.textContent = text; if (className) element.className = className; return element; }
    function button(text, action, primary) { const element = node('button', text, 'btn ' + (primary ? 'btn-primary' : 'btn-outline-secondary')); element.type = 'button'; element.onclick = action; return element; }

    // Register on the shared modal entry point; retain the original JSON model throughout editing.
    window.DashboardModals.showRouteEditor = function (config) {
        const existing=document.querySelector('#console-route-editor');if(existing?.open)return;existing?.remove();
        const cluster=config.type==='cluster', kind=cluster?'Cluster':'Route';
        const opener = document.activeElement, original = clone(config.data), dialog = node('dialog', null, 'console-route-editor');
        dialog.id = 'console-route-editor'; dialog.setAttribute('aria-labelledby', 'route-editor-title');
        const header = node('header'), title = node('h2', config.title); title.id = 'route-editor-title'; header.append(title);
        const id = node('input'); id.value = config.id || ''; id.readOnly = !!config.id; id.id = 'route-editor-id'; id.required = true;
        const idLabel = node('label', kind+' ID'); idLabel.htmlFor = id.id; header.append(idLabel, id);
        const hint = node('p', label('表单只修改操作过的字段，其余配置保持原样。高级 JSON 不支持的字段会由服务器明确拒绝，草稿保留。', 'The form changes only edited fields. Unsupported JSON properties are rejected by the server; the draft is retained.'), 'text-muted');
        const error = node('p', null, 'text-danger'); error.id = 'route-editor-error'; error.setAttribute('role', 'alert');
        const tabs = node('div', null, 'route-editor-tabs'); tabs.setAttribute('role', 'group'); tabs.setAttribute('aria-label', label('编辑模式', 'Editor mode'));
        const body = node('section', null, 'route-editor-body'), form = node('div', null, 'route-editor-fields');
        const json = node('textarea'); json.id = 'route-editor-json'; json.setAttribute('aria-label', cluster?label('完整集群 JSON','Complete cluster JSON'):label('完整路由 JSON', 'Complete route JSON')); json.spellcheck = false; json.value = JSON.stringify(original, null, 2); json.hidden = true;
        const diff = node('div', null, 'route-editor-diff'); diff.hidden = true; diff.setAttribute('aria-live', 'polite');
        let model = clone(original), mode = 'form', busy = false, saved = false, schema = null;
        const changed = new Set(), inputs = new Map();
        const fields = cluster?[['LoadBalancingPolicy',label('负载均衡策略','Load balancing policy')],['Destinations',label('节点（JSON 对象）','Destinations (JSON object)')]]:[ ['ClusterId', 'Cluster ID'], ['Order', label('优先级（整数或 null）', 'Order (integer or null)')], ['Match.Path', label('匹配路径', 'Match path')], ['Match.Methods', label('方法（JSON 数组或 null）', 'Methods (JSON array or null)')], ['Match.Hosts', label('主机（JSON 数组或 null）', 'Hosts (JSON array or null)')] ];
        const get = (data, path) => path.split('.').reduce((value, key) => value?.[key], data);
        function renderForm() {
            form.replaceChildren(); inputs.clear(); changed.clear();
            fields.forEach(([path, text]) => {
                const wrapper = node('div'), fieldLabel = node('label', text), input = node('input'); input.id = 'route-field-' + path.replace('.', '-'); fieldLabel.htmlFor = input.id; input.dataset.path = path;
                const value = get(model, path); input.value = path === 'Destinations' || path === 'Order' || path.endsWith('Methods') || path.endsWith('Hosts') ? (value === undefined ? '' : JSON.stringify(value)) : (value ?? '');
                if (path.startsWith('Match.') && model.Match != null && (typeof model.Match !== 'object' || Array.isArray(model.Match))) input.disabled = true;
                input.oninput = () => { changed.add(path); diff.hidden = true; }; inputs.set(path, input); wrapper.append(fieldLabel, input); form.append(wrapper);
            });
        }
        function readDraft() {
            if (mode === 'json') { const value = window.DashboardUtils.parseJsonLenient(json.value); if (!value || typeof value !== 'object' || Array.isArray(value)) throw new Error(label('JSON 根节点必须是对象。', 'JSON root must be an object.')); model = value; }
            else {
                const next = clone(model);
                changed.forEach(path => {
                    const input = inputs.get(path); let value = input.value;
                    if (path === 'Order') { value = value.trim() === '' || value.trim() === 'null' ? null : Number(value); if (value !== null && !Number.isInteger(value)) throw new Error(label('优先级必须是整数或 null。', 'Order must be an integer or null.')); }
                    if (path.endsWith('Methods') || path.endsWith('Hosts')) { value = value.trim() ? JSON.parse(value) : null; if (value != null && (!Array.isArray(value) || value.some(item => typeof item !== 'string'))) throw new Error(path + label('必须是字符串数组或 null。', ' must be a string array or null.')); }
                    if(path==='Destinations'){value=JSON.parse(value);if(!value||typeof value!=='object'||Array.isArray(value))throw new Error(label('节点必须是 JSON 对象。','Destinations must be a JSON object.'));}
                    const parts = path.split('.'); if (parts.length === 1) next[path] = value; else { if (!next.Match) next.Match = {}; next.Match[parts[1]] = value; }
                });
                model = next;
            }
            return clone(model);
        }
        function run(action) { if (busy) return; error.textContent = ''; try { action(); } catch (ex) { error.textContent = ex.message; } }
        function switchMode(next) { run(() => { readDraft(); mode = next; json.hidden = mode !== 'json'; form.hidden = mode !== 'form'; if (mode === 'json') { json.value = JSON.stringify(model, null, 2); json.focus(); } else renderForm(); formButton.setAttribute('aria-pressed', String(mode === 'form')); jsonButton.setAttribute('aria-pressed', String(mode === 'json')); }); }
        const formButton = button(label('表单', 'Form'), () => switchMode('form')), jsonButton = button(label('高级 JSON', 'Advanced JSON'), () => switchMode('json')); formButton.setAttribute('aria-pressed', 'true'); jsonButton.setAttribute('aria-pressed', 'false'); tabs.append(formButton, jsonButton);
        function validate() {
            const value = readDraft();
            if (!id.value.trim()) throw new Error(kind+' ID ' + label('不能为空。', 'is required.'));
            if(cluster){if(!value.Destinations||!Object.keys(value.Destinations).length)throw new Error(label('至少需要一个节点。','At least one destination is required.'));for(const destination of Object.values(value.Destinations)){if(!destination||typeof destination.Address!=='string'||!/^https?:\/\//i.test(destination.Address))throw new Error(label('每个节点必须有 HTTP 或 HTTPS 地址。','Every destination requires an HTTP or HTTPS address.'));}}
            else{if (typeof value.ClusterId !== 'string' || !value.ClusterId.trim()) throw new Error('ClusterId ' + label('不能为空。', 'is required.'));
            if (!value.Match || (!value.Match.Path && !value.Match.Hosts?.length)) throw new Error(label('至少配置匹配路径或主机。', 'Match path or hosts is required.'));}
            if (schema && window.DashboardSchemaValidator) { const result = window.DashboardSchemaValidator.validate(value, schema); if (!result.valid) throw new Error(result.errors.map(item => item.path + ': ' + item.message).join('\n')); }
            return value;
        }
        function preview() { run(() => { const value = validate(); const changes = window.DashboardDiffPanel.computeDiff(original, value); diff.replaceChildren(node('h3', label('变更预览', 'Changes'))); if (!changes.length) diff.append(node('p', label('没有配置变更。', 'No configuration changes.'))); changes.forEach(change => { const row = node('div'), name = node('strong', change.path + ' · ' + change.type), before = node('pre', JSON.stringify(change.oldValue)), after = node('pre', JSON.stringify(change.newValue)); row.append(name, before, after); diff.append(row); }); diff.hidden = false; }); }
        function isDirty() { try { return JSON.stringify(readDraft()) !== JSON.stringify(original) || id.value.trim() !== (config.id || ''); } catch (_) { return true; } }
        function close() {
            if (busy) return;
            if (!saved && isDirty()) {
                const confirmation = node('dialog', null, 'route-discard-dialog'); confirmation.setAttribute('aria-label', label('确认放弃草稿', 'Discard draft')); confirmation.append(node('p', label('当前草稿未保存，是否放弃？', 'Discard the unsaved draft?')), button(label('继续编辑', 'Keep editing'), () => confirmation.close()), button(label('放弃草稿', 'Discard draft'), () => { confirmation.close(); saved = true; dialog.close(); })); confirmation.onclose = () => confirmation.remove(); document.body.append(confirmation); confirmation.showModal(); return;
            }
            dialog.close();
        }
        const footer = node('footer'), save = button(label('保存', 'Save'), async () => {
            if (busy) return; error.textContent = ''; let value; try { value = validate(); } catch (ex) { error.textContent = ex.message; return; }
            busy = true; dialog.setAttribute('aria-busy', 'true'); dialog.querySelectorAll('button,input,textarea').forEach(element => { element.dataset.wasDisabled = String(element.disabled); element.disabled = true; });
            try { await config.onSave(value, id.value.trim()); saved = true; dialog.close(); }
            catch (ex) { error.textContent = ex.message + label(' 草稿已保留，可核对后重试。', ' Draft retained; review and retry.'); }
            finally { busy = false; dialog.setAttribute('aria-busy', 'false'); dialog.querySelectorAll('button,input,textarea').forEach(element => element.disabled = element.dataset.wasDisabled === 'true'); }
        }, true);
        footer.append(button(label('校验', 'Validate'), () => run(() => { validate(); error.textContent = label('校验通过。', 'Validation passed.'); })), button(label('变更预览', 'Preview changes'), preview), button(label('取消', 'Cancel'), close), save);
        body.append(form, json, diff); dialog.append(header, hint, tabs, error, body, footer); document.body.append(dialog); renderForm(); dialog.showModal();
        dialog.addEventListener('cancel', event => { event.preventDefault(); close(); }); dialog.onclose = () => { dialog.remove(); opener?.focus(); };
        const beforeUnload = event => { if (!saved && isDirty()) { event.preventDefault(); event.returnValue = ''; } }; window.addEventListener('beforeunload', beforeUnload); dialog.addEventListener('close', () => window.removeEventListener('beforeunload', beforeUnload));
        window.DashboardModals.loadSchema(cluster?'cluster':'route').then(value => { if (dialog.isConnected) schema = value; }).catch(() => { if (dialog.isConnected) hint.textContent += label(' Schema 暂不可用，服务端仍会校验。', ' Schema unavailable; server validation remains active.'); });
        return dialog;
    };
    window.DashboardModals.showClusterEditor=config=>window.DashboardModals.showRouteEditor({...config,type:'cluster'});
})();
