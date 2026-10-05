function encodeSegment(value){return encodeURIComponent(value).replace(/'/g,'%27');}
const labels={overview:(window.SecurityText?.literal('安全总览') ?? '安全总览'),users:(window.SecurityText?.literal('用户管理') ?? '用户管理'),roles:(window.SecurityText?.literal('角色管理') ?? '角色管理'),systems:(window.SecurityText?.literal('系统管理') ?? '系统管理'),applications:(window.SecurityText?.literal('应用登记') ?? '应用登记'),reconciliation:(window.SecurityText?.literal('Client 对账') ?? 'Client 对账'),resources:(window.SecurityText?.literal('权限资源') ?? '权限资源'),clients:(window.SecurityText?.literal('Client 管理') ?? 'Client 管理'),migrations:(window.SecurityText?.literal('身份关联') ?? '身份关联'),audit:(window.SecurityText?.literal('IAM 审计日志') ?? 'IAM 审计日志'),deliveries:(window.SecurityText?.literal('权限投递') ?? '权限投递'),sessions:(window.SecurityText?.literal('登录会话') ?? '登录会话'),operations:(window.SecurityText?.literal('IAM 运维') ?? 'IAM 运维')};
let view='users';
let renderSequence=0;
const token=()=>localStorage.getItem('industrial_access_token')||'';
const gatewayClientId='industrial-gateway-web';
function safeReturnUrl(value){return value&&value.startsWith('/')&&!value.startsWith('//')?value:'';}
function requestedReturnUrl(){return safeReturnUrl(new URLSearchParams(location.search).get('returnUrl'));}
function buildTree(items){const byParent=new Map();const known=new Set(items.map(x=>String(x.code)));for(const item of items){const key=item.parentCode&&known.has(String(item.parentCode))?String(item.parentCode):'';if(!byParent.has(key))byParent.set(key,[]);byParent.get(key).push(item);}for(const list of byParent.values())list.sort((a,b)=>(a.sort||0)-(b.sort||0)||String(a.code).localeCompare(String(b.code)));const nodes=new Map();items.forEach(i=>nodes.set(String(i.code),{item:i,children:[]}));const roots=[];for(const item of items){const node=nodes.get(String(item.code));const pk=item.parentCode&&known.has(String(item.parentCode))?String(item.parentCode):'';if(pk&&nodes.has(pk))nodes.get(pk).children.push(node);else roots.push(node);}return roots;}
function toggleTreeNode(btn){const node=btn.closest('.resource-tree-node');if(!node)return;const children=node.querySelector(':scope > .tree-children');if(!children)return;const collapsed=children.style.display==='none';children.style.display=collapsed?'':'none';btn.textContent=collapsed?'▾':'▸';btn.setAttribute('aria-expanded',String(collapsed));}
function collapsibleTreeHtml(system,items,renderRow,isSelected){const roots=buildTree(items);const expanded=new Set();function hasSelected(node){if(isSelected&&isSelected(String(node.item.code)))return true;return node.children.some(hasSelected);}if(isSelected){(function mark(nodes){for(const n of nodes){if(n.children.length&&hasSelected(n))expanded.add(String(n.item.code));mark(n.children);}})(roots);}function nodeHtml(node,depth){const hasCh=node.children.length>0;const code=String(node.item.code);const isExpanded=expanded.has(code);const toggle=hasCh?(window.SecurityText?.literal('<button class="tree-toggle" aria-label="展开或收起资源" aria-expanded="') ?? '<button class="tree-toggle" aria-label="展开或收起资源" aria-expanded="')+isExpanded+'" data-code="'+esc(code)+(window.SecurityText?.literal('" onclick="event.stopPropagation();toggleTreeNode(this)" title="展开/收起">') ?? '" onclick="event.stopPropagation();toggleTreeNode(this)" title="展开/收起">')+(isExpanded?'▾':'▸')+'</button>':'<span class="tree-toggle-spacer"></span>';const childrenHtml=hasCh?'<div class="tree-children" style="'+(isExpanded?'':'display:none')+'">'+node.children.map(c=>nodeHtml(c,depth+1)).join('')+'</div>':'';return '<div class="resource-tree-node">'+toggle+renderRow(node.item,depth)+childrenHtml+'</div>';}return '<section class="resource-tree"><h3>'+esc(system)+'</h3>'+roots.map(r=>nodeHtml(r,0)).join('')+'</section>';}
const redirectUri=()=>location.origin+'/platform/security/callback';

let rolePermSelected=new Set();let rolePermHistory=[];let rolePermGroups=new Map();let rolePermAllSelected=false;let rolePermCanWildcard=true;let rolePermOriginal='';
function rolePermMatches(item,kw){return !kw||(item.name||'').toLowerCase().includes(kw)||(item.code||'').toLowerCase().includes(kw);}
function rolePermissionTreeHtml(system,items,kw){const byParent=new Map();const known=new Set(items.map(x=>String(x.code)));for(const item of items){const key=item.parentCode&&known.has(String(item.parentCode))?String(item.parentCode):'';if(!byParent.has(key))byParent.set(key,[]);byParent.get(key).push(item);}for(const list of byParent.values())list.sort((a,b)=>(a.sort||0)-(b.sort||0)||String(a.code).localeCompare(String(b.code)));const nodes=new Map();items.forEach(i=>nodes.set(String(i.code),{item:i,children:[]}));const roots=[];for(const item of items){const node=nodes.get(String(item.code));const pk=item.parentCode&&known.has(String(item.parentCode))?String(item.parentCode):'';if(pk&&nodes.has(pk))nodes.get(pk).children.push(node);else roots.push(node);}const expanded=new Set();function hasSelectedInTree(node){if(rolePermSelected.has(String(node.item.code)))return true;return node.children.some(hasSelectedInTree);}if(kw){(function mark(nodes){for(const n of nodes){if(n.children.some(c=>rolePermMatches(c.item,kw)))expanded.add(String(n.item.code));mark(n.children);}})(roots);}else{(function mark(nodes){for(const n of nodes){if(n.children.length&&hasSelectedInTree(n))expanded.add(String(n.item.code));mark(n.children);}})(roots);}function nodeHtml(node,depth){const hasCh=node.children.length>0;const code=String(node.item.code);const isExpanded=expanded.has(code);const toggle=hasCh?(window.SecurityText?.literal('<button class="tree-toggle" aria-label="展开或收起权限" aria-expanded="') ?? '<button class="tree-toggle" aria-label="展开或收起权限" aria-expanded="')+isExpanded+'" onclick="event.stopPropagation();toggleTreeNode(this)">'+(isExpanded?'▾':'▸')+'</button>':'<span class="tree-toggle-spacer"></span>';const childrenHtml=hasCh?'<div class="tree-children" style="'+(isExpanded?'':'display:none')+'">'+node.children.map(c=>nodeHtml(c,depth+1)).join('')+'</div>':'';const checked=rolePermAllSelected?'disabled':(rolePermSelected.has(code)?'checked':'');return '<div class="resource-tree-node">'+toggle+'<label class="permission-row"><input type="checkbox" data-permission-code="'+esc(code)+'" onchange="onPermissionToggle(this)" '+checked+'/><span>'+esc(node.item.name||code)+'<br/><small>'+esc(code)+' · '+esc(node.item.type)+'</small></span></label>'+childrenHtml+'</div>';}return '<section class="resource-tree"><h3>'+esc(system)+'</h3>'+roots.map(r=>nodeHtml(r,0)).join('')+'</section>';}
function permissionChanges(){const before=new Set(JSON.parse(rolePermOriginal||'[]'));const after=new Set(rolePermAllSelected?['*']:[...rolePermSelected].filter(x=>x!=='*'));return {added:[...after].filter(x=>!before.has(x)).sort(),removed:[...before].filter(x=>!after.has(x)).sort()};}
function renderRolePermissionTree(kw){
    const system=document.getElementById('permissionSystem')?.value||'';const onlySelected=document.getElementById('permissionSelected')?.checked;
    const groupsHtml=[...rolePermGroups.entries()].filter(([key])=>!system||key===system).map(([key,items])=>{
        const matched=new Set(),lookup=new Map(items.map(item=>[String(item.code),item]));
        for(const item of items){if(rolePermMatches(item,kw)&&(!onlySelected||rolePermSelected.has(item.code))){matched.add(item.code);let parent=item.parentCode;while(parent&&lookup.has(parent)&&!matched.has(parent)){matched.add(parent);parent=lookup.get(parent).parentCode;}}}
        const filtered=items.filter(item=>matched.has(item.code));return filtered.length?rolePermissionTreeHtml(key,filtered,kw):'';
    }).join('');
    const history=rolePermHistory.filter(item=>(!system||item.systemCode===system)&&rolePermMatches(item,kw));
    const historyHtml=history.length?(window.SecurityText?.literal('<section class="resource-tree permission-history"><h3>历史失效授权</h3><p class="muted">以下授权目前不生效，保存其他修改时会保留。仅通过明确移除操作删除；移除后不能在此重新授予失效资源。</p>') ?? '<section class="resource-tree permission-history"><h3>历史失效授权</h3><p class="muted">以下授权目前不生效，保存其他修改时会保留。仅通过明确移除操作删除；移除后不能在此重新授予失效资源。</p>')+history.map(item=>'<div class="permission-history-row"><span><strong>'+esc(item.name||item.code)+'</strong><br><small>'+esc(item.code)+' · '+esc(item.reason)+'</small></span><button type="button" class="secondary" data-remove-history="'+esc(item.code)+'" '+(!rolePermSelected.has(item.code)||rolePermAllSelected?'disabled':'')+'>'+(!rolePermSelected.has(item.code)?(window.SecurityText?.literal('已从草稿移除') ?? '已从草稿移除'):(window.SecurityText?.literal('移除授权') ?? '移除授权'))+'</button></div>').join('')+'</section>':'';
    document.getElementById('permissionBody').innerHTML='<label class="permission-row permission-wildcard"><input id="permissionAll" type="checkbox" '+(rolePermAllSelected?'checked':'')+(window.SecurityText?.literal(' onchange="toggleAllPermissions()"/><span><strong>全部权限 (*)</strong><br><small>仅平台管理能力允许授予通配权限。</small></span></label>') ?? ' onchange="toggleAllPermissions()"/><span><strong>全部权限 (*)</strong><br><small>仅平台管理能力允许授予通配权限。</small></span></label>')+(groupsHtml||(window.SecurityText?.literal('<p class="muted">当前筛选下没有可授权资源。</p>') ?? '<p class="muted">当前筛选下没有可授权资源。</p>'))+historyHtml;
    document.getElementById('permissionAll').disabled=!rolePermCanWildcard;
    document.querySelectorAll('[data-remove-history]').forEach(button=>button.onclick=()=>{rolePermSelected.delete(button.dataset.removeHistory);renderRolePermissionTree(document.getElementById('permissionSearch').value.trim().toLowerCase());});
    updatePermissionHint();
}
function updatePermissionHint(){const changes=permissionChanges();document.getElementById('permissionHint').textContent=(rolePermAllSelected?(window.SecurityText?.literal('已选择全部权限') ?? '已选择全部权限'):(window.SecurityText?.literal('已选 ') ?? '已选 ')+[...rolePermSelected].filter(code=>code!=='*').length+(window.SecurityText?.literal(' 项（含隐藏项和历史授权）') ?? ' 项（含隐藏项和历史授权）'))+(window.SecurityText?.literal(' · 新增 ') ?? ' · 新增 ')+changes.added.length+(window.SecurityText?.literal(' / 移除 ') ?? ' / 移除 ')+changes.removed.length;document.getElementById('permissionDiff').textContent=(window.SecurityText?.literal('新增：') ?? '新增：')+(changes.added.join('、')||(window.SecurityText?.literal('无') ?? '无'))+(window.SecurityText?.literal('\n移除：') ?? '\n移除：')+(changes.removed.join('、')||(window.SecurityText?.literal('无') ?? '无'));}
function onPermissionToggle(cb){
    const node=cb.closest('.resource-tree-node');if(!node)return;
    node.querySelectorAll(':scope > .tree-children [data-permission-code]').forEach(box=>{box.checked=cb.checked;box.indeterminate=false;});
    updateAncestors(node);
    document.querySelectorAll('#permissionBody [data-permission-code]').forEach(box=>{if(box.checked)rolePermSelected.add(box.dataset.permissionCode);else rolePermSelected.delete(box.dataset.permissionCode);});
    updatePermissionHint();
}
function updateAncestors(node){let parent=node.parentElement?node.parentElement.closest('.resource-tree-node'):null;while(parent){const box=parent.querySelector(':scope > .permission-row > input[data-permission-code]');if(!box)break;const direct=[...parent.querySelectorAll(':scope > .tree-children > .resource-tree-node > .permission-row > input[data-permission-code]')];const checkedCount=direct.filter(c=>c.checked).length;if(direct.length&&checkedCount===direct.length){box.checked=true;box.indeterminate=false;}else if(checkedCount===0){box.checked=false;box.indeterminate=false;}else{box.checked=false;box.indeterminate=true;}parent=parent.parentElement?parent.parentElement.closest('.resource-tree-node'):null;}}
function expandAllPermissions(){document.querySelectorAll('#permissionBody .tree-children').forEach(c=>c.style.display='');document.querySelectorAll('#permissionBody .tree-toggle').forEach(b=>{b.textContent='▾';b.setAttribute('aria-expanded','true');});}
function collapseAllPermissions(){document.querySelectorAll('#permissionBody .tree-children').forEach(c=>c.style.display='none');document.querySelectorAll('#permissionBody .tree-toggle').forEach(b=>{b.textContent='▸';b.setAttribute('aria-expanded','false');});}
var openRolePermissions=async function(encodedCode,role,canWildcard=true){
    const dialog=document.getElementById('permissionDialog');
    if(dialog.open){if(editingRoleCode===decodeURIComponent(encodedCode)){document.getElementById('permissionSearch').focus();return;}closePermissionDialog(()=>openRolePermissions(encodedCode,role,canWildcard));return;}
    editingRoleCode=decodeURIComponent(encodedCode);rolePermCanWildcard=canWildcard;rolePermOriginal='';rolePermSelected=new Set();rolePermGroups=new Map();rolePermHistory=[];rolePermAllSelected=false;const requestedRole=editingRoleCode;
    const body=document.getElementById('permissionBody'),save=document.getElementById('permissionSave');
    dialog.dataset.busy='false';dialog.oncancel=event=>{event.preventDefault();closePermissionDialog();};
    if(innerWidth>=1100){dialog.classList.add('permission-side-panel');document.body.classList.add('role-permissions-open');dialog.show();}else dialog.showModal();
    dialog.onclose=()=>{if(!dialog.open){dialog.classList.remove('permission-side-panel');document.body.classList.remove('role-permissions-open');}};
    document.getElementById('permissionHint').textContent=(window.SecurityText?.literal('加载当前角色授权…') ?? '加载当前角色授权…');document.getElementById('permissionSearch').value='';document.getElementById('permissionSystem').innerHTML=(window.SecurityText?.literal('<option value="">全部系统</option>') ?? '<option value="">全部系统</option>');document.getElementById('permissionSelected').checked=false;const loadingControls=[...dialog.querySelectorAll('.perm-toolbar input,.perm-toolbar select,.perm-toolbar button')];loadingControls.forEach(element=>element.disabled=true);
    save.disabled=true;document.getElementById('permissionError').textContent='';document.getElementById('permissionDiff').textContent='';
    document.getElementById('permissionTitle').textContent=(window.SecurityText?.literal('角色权限：') ?? '角色权限：')+(role?.name||role?.code||requestedRole);body.textContent=(window.SecurityText?.literal('加载中…') ?? '加载中…');
    try{
        const [resources,selected,systems]=await Promise.all([api('/resources'),api('/v2/roles/'+encodeSegment(requestedRole)+'/permissions'),api('/systems')]);
        if(editingRoleCode!==requestedRole||!dialog.open)return;
        rolePermSelected=new Set(selected||[]);rolePermAllSelected=rolePermSelected.has('*');rolePermOriginal=JSON.stringify([...rolePermSelected].sort());rolePermGroups=new Map();rolePermHistory=[];
        const disabledSystems=new Set(systems.filter(item=>!item.enabled).map(item=>item.code)),known=new Map(resources.map(item=>[item.code,item]));
        const available=resources.filter(item=>item.enabled&&!item.deprecated&&!disabledSystems.has(item.systemCode)&&(!role||role.scopeType==='Platform'||item.systemCode===role.systemCode));
        for(const item of available){if(!rolePermGroups.has(item.systemCode))rolePermGroups.set(item.systemCode,[]);rolePermGroups.get(item.systemCode).push(item);}
        const activeCodes=new Set(available.map(item=>item.code));
        for(const code of rolePermSelected){if(code==='*'||activeCodes.has(code))continue;const item=known.get(code);rolePermHistory.push({...item,code,systemCode:item?.systemCode||'',reason:!item?(window.SecurityText?.literal('资源不在目录中') ?? '资源不在目录中'):item.deprecated?(window.SecurityText?.literal('资源已废弃') ?? '资源已废弃'):!item.enabled?(window.SecurityText?.literal('资源已停用') ?? '资源已停用'):disabledSystems.has(item.systemCode)?(window.SecurityText?.literal('所属系统已停用') ?? '所属系统已停用'):(window.SecurityText?.literal('不在当前角色作用域') ?? '不在当前角色作用域')});}
        const systemNames=new Set([...rolePermGroups.keys(),...rolePermHistory.map(item=>item.systemCode)].filter(Boolean));
        document.getElementById('permissionSystem').innerHTML=(window.SecurityText?.literal('<option value="">全部系统</option>') ?? '<option value="">全部系统</option>')+[...systemNames].sort().map(code=>'<option value="'+esc(code)+'">'+esc(code)+'</option>').join('');
        document.getElementById('permissionSearch').value='';document.getElementById('permissionSelected').checked=false;renderRolePermissionTree('');save.disabled=false;
        loadingControls.forEach(element=>element.disabled=false);document.getElementById('permissionSearch').focus();
    }catch(error){if(editingRoleCode===requestedRole)body.textContent=(window.SecurityText?.literal('无法加载权限资源：') ?? '无法加载权限资源：')+error.message;}
};
document.querySelector('#permissionSearch').addEventListener('input',e=>renderRolePermissionTree(e.target.value.trim().toLowerCase()));
for(const id of ['permissionSystem','permissionSelected'])document.getElementById(id).addEventListener('change',()=>renderRolePermissionTree(document.getElementById('permissionSearch').value.trim().toLowerCase()));
async function api(path, options = {}) {
    const headers = new Headers(options.headers || {});
    if (token()) headers.set('Authorization', 'Bearer ' + token());
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), 15000);
    try {
        const response = await fetch('/api/iam' + path, { ...options, headers, signal: controller.signal });
        if (response.status === 401) document.querySelector('#authNotice').style.display = 'block';
        if (!response.ok) {
            const data = await response.json().catch(() => null);
            const fallback = response.status === 401 ? (window.SecurityText?.literal('登录已过期，请重新登录。') ?? '登录已过期，请重新登录。')
                : response.status === 403 ? (window.SecurityText?.literal('当前账号没有此操作权限，请联系管理员。') ?? '当前账号没有此操作权限，请联系管理员。')
                : response.status === 409 ? (window.SecurityText?.literal('数据已变化或操作存在冲突，请刷新后重试。') ?? '数据已变化或操作存在冲突，请刷新后重试。')
                : (window.SecurityText?.literal('请求失败（') ?? '请求失败（') + response.status + (window.SecurityText?.literal('），请稍后重试。') ?? '），请稍后重试。');
            const detail = response.status < 500 && data && (data.error || data.detail || data.title);
            throw new Error((typeof detail === 'string' ? fallback + ' ' + detail : fallback) + (data?.traceId ? ' TraceId: ' + data.traceId : ''));
        }
        return response.status === 204 ? null : await response.json();
    } catch (error) {
        if (error.name === 'AbortError') throw new Error((window.SecurityText?.literal('请求超时，请检查网络后重试。') ?? '请求超时，请检查网络后重试。'));
        throw error;
    } finally { clearTimeout(timer); }
}
function toBase64Url(bytes){let s='';for(const b of bytes)s+=String.fromCharCode(b);return btoa(s).replace(/\+/g,'-').replace(/\//g,'_').replace(/=+$/,'');}
async function sha256(value){return new Uint8Array(await crypto.subtle.digest('SHA-256',new TextEncoder().encode(value)));}
async function beginIamLogin(){const userName=document.querySelector('#iamUserName').value.trim();const password=document.querySelector('#iamPassword').value;if(!userName||!password){alertDialog((window.SecurityText?.literal('提示') ?? '提示'),(window.SecurityText?.literal('请输入 IAM 用户名和密码。') ?? '请输入 IAM 用户名和密码。'));return;}const button=document.querySelector('#iamLogin');button.disabled=true;try{const login=await fetch('/platform/security/login',{method:'POST',headers:{'Content-Type':'application/json'},credentials:'include',body:JSON.stringify({userName,password})});if(!login.ok)throw new Error((window.SecurityText?.literal('IAM 登录失败（用户名或密码错误）。') ?? 'IAM 登录失败（用户名或密码错误）。'));document.querySelector('#iamPassword').value='';if(await IamPassword.handleLogin(await login.json())){button.disabled=false;return;}const returnUrl=requestedReturnUrl();if(returnUrl)localStorage.setItem('industrial_login_return_url',returnUrl);else localStorage.removeItem('industrial_login_return_url');const bytes=new Uint8Array(32);crypto.getRandomValues(bytes);const verifier=toBase64Url(bytes);const state=toBase64Url(crypto.getRandomValues(new Uint8Array(24)));localStorage.setItem('industrial_pkce_verifier',verifier);localStorage.setItem('industrial_pkce_state',state);const challenge=toBase64Url(await sha256(verifier));const query=new URLSearchParams({client_id:gatewayClientId,response_type:'code',redirect_uri:redirectUri(),scope:'openid profile industrial-platform',code_challenge:challenge,code_challenge_method:'S256',state});location.href='/connect/authorize?'+query.toString();}catch(e){document.querySelector('#error').textContent=e.message;button.disabled=false;}}
async function completePkceLogin(){const query=new URLSearchParams(location.search);const code=query.get('code');if(query.get('error')){document.querySelector('#error').textContent=(window.SecurityText?.literal('IAM 授权失败：') ?? 'IAM 授权失败：')+(query.get('error_description')||query.get('error'));return false;}if(!code)return false;const state=query.get('state');if(!state||state!==localStorage.getItem('industrial_pkce_state')){document.querySelector('#error').textContent=(window.SecurityText?.literal('IAM 登录状态校验失败，请重新登录。') ?? 'IAM 登录状态校验失败，请重新登录。');return false;}const body=new URLSearchParams({grant_type:'authorization_code',client_id:gatewayClientId,code,redirect_uri:redirectUri(),code_verifier:localStorage.getItem('industrial_pkce_verifier')||''});const response=await fetch('/connect/token',{method:'POST',headers:{'Content-Type':'application/x-www-form-urlencoded'},body});if(!response.ok){document.querySelector('#error').textContent=(window.SecurityText?.literal('IAM 令牌交换失败（') ?? 'IAM 令牌交换失败（')+response.status+'）。';return false;}const result=await response.json();localStorage.setItem('industrial_access_token',result.access_token);if(result.refresh_token)localStorage.setItem('industrial_refresh_token',result.refresh_token);localStorage.removeItem('industrial_pkce_verifier');localStorage.removeItem('industrial_pkce_state');const returnUrl=safeReturnUrl(localStorage.getItem('industrial_login_return_url'));localStorage.removeItem('industrial_login_return_url');if(returnUrl){location.replace(returnUrl);return true;}history.replaceState({},'',location.pathname);return true;}
function esc(v){return String(v??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));}
function table(headers, rows) {
    const body = rows.length ? rows.join('') : '<tr><td colspan="' + headers.length + (window.SecurityText?.literal('" class="muted">暂无记录，可刷新重试。</td></tr>') ?? '" class="muted">暂无记录，可刷新重试。</td></tr>');
    return '<table><thead><tr>' + headers.map(x => '<th scope="col">' + esc(x) + '</th>').join('') + '</tr></thead><tbody>' + body + '</tbody></table>';
}
async function render(){if(document.getElementById('permissionDialog').open){closePermissionDialog(()=>render());return;}const sequence=++renderSequence;const selectedView=view;document.querySelector('#content').setAttribute('aria-busy','true');document.querySelector('#summary').textContent='';document.querySelector('#title').textContent=labels[view];document.querySelector('#error').textContent='';document.querySelector('#content').textContent=(window.SecurityText?.literal('加载中…') ?? '加载中…');try{
 let data, rows;
 if(window.SecurityRegistry?.handles(selectedView)||selectedView==='users'||selectedView==='overview'||selectedView==='operations'){
    const permissions=new Set(await api('/capabilities'));
    if(sequence!==renderSequence)return;
    const can=code=>permissions.has('IAM.Administration')||permissions.has(code);
    const required={overview:'IAM.Administration',users:'Platform.User.View',roles:'Platform.Role.View',systems:'Platform.System.View',applications:'Platform.System.View',resources:'Platform.System.View',clients:'Platform.Client.View',reconciliation:'Platform.Client.View',migrations:'Platform.User.View',audit:'Platform.Audit.View',deliveries:'Platform.PermissionDelivery.View',operations:'IAM.Administration'};
    document.querySelectorAll('.security-link[data-view]').forEach(link=>{link.hidden=!!required[link.dataset.view]&&!can(required[link.dataset.view]);link.style.display=link.hidden?'none':'';});
    if(required[selectedView]&&!can(required[selectedView])){view='sessions';return render();}
    const context={api,esc,table,formDialog,alertDialog,confirmDialog,createUser,reload:render,can,isCurrent:()=>sequence===renderSequence&&view===selectedView,
        openRolePermissions:role=>openRolePermissions(encodeSegment(role.id),role,can('IAM.Administration'))};
    if(selectedView==='overview')await window.SecurityOverview.render(context);
    else if(selectedView==='users')await window.SecurityUsers.render(context);
    else if(selectedView==='operations')await window.SecurityOperations.render(context);
    else await window.SecurityRegistry.render(context,selectedView);
    return;
 }

 if(selectedView==='sessions'){
    await window.SecuritySessions.render({api,esc,table,formDialog,reload:render,isCurrent:()=>sequence===renderSequence&&view==='sessions'});
    return;
 }
 if(selectedView==='deliveries'){
    await window.SecurityDeliveries.render({api,esc,table,formDialog,alertDialog,reload:render,isCurrent:()=>sequence===renderSequence&&view==='deliveries'});
    return;
 }
 if(selectedView==='users'){data=await api('/users');if(sequence!==renderSequence)return;rows=data.map(x=>`<tr><td>${esc(x.userName)}</td><td>${esc(x.displayName)}</td><td>${esc(x.tenant)}</td><td>${x.enabled?'<span class="badge">'+(x.mustChangePassword?(window.SecurityText?.literal('待首次改密') ?? '待首次改密'):'Active')+'</span>':'<span class="badge off">Disabled</span>'}</td><td>${esc(x.permissionVersion)}</td><td>${esc(x.lastLoginAt||'')}</td><td><button class="secondary" onclick="toggleUser('${x.id}',${!x.enabled})">${x.enabled?(window.SecurityText?.literal('禁用') ?? '禁用'):(window.SecurityText?.literal('启用') ?? '启用')}</button> <button class="secondary" onclick="editProfile('${x.id}','${encodeSegment(x.displayName||'')}','${encodeSegment(x.email||'')}','${encodeSegment(x.phone||'')}${window.SecurityText?.literal("')\">资料</button> <button class=\"secondary\" onclick=\"toggleLockout('") ?? "')\">资料</button> <button class=\"secondary\" onclick=\"toggleLockout('"}${x.id}${window.SecurityText?.literal("')\">锁定/解锁</button> <button class=\"secondary\" onclick=\"resetPassword('") ?? "')\">锁定/解锁</button> <button class=\"secondary\" onclick=\"resetPassword('"}${x.id}${window.SecurityText?.literal("')\">重置密码</button> <button class=\"secondary\" onclick=\"bindUserRoles('") ?? "')\">重置密码</button> <button class=\"secondary\" onclick=\"bindUserRoles('"}${x.id}${window.SecurityText?.literal("')\">角色绑定</button> <button class=\"secondary\" onclick=\"setSystemAccess('") ?? "')\">角色绑定</button> <button class=\"secondary\" onclick=\"setSystemAccess('"}${x.id}${window.SecurityText?.literal("')\">系统访问</button> <button class=\"secondary\" onclick=\"viewUserPermissions('") ?? "')\">系统访问</button> <button class=\"secondary\" onclick=\"viewUserPermissions('"}${x.id}${window.SecurityText?.literal("')\">查看权限</button></td></tr>") ?? "')\">查看权限</button></td></tr>"}`);document.querySelector('#content').innerHTML=`${window.SecurityText?.literal("<div class=\"toolbar\"><button class=\"primary\" onclick=\"createUser()\">新增用户</button></div>") ?? "<div class=\"toolbar\"><button class=\"primary\" onclick=\"createUser()\">新增用户</button></div>"}${table([(window.SecurityText?.literal('用户名') ?? '用户名'),(window.SecurityText?.literal('显示名') ?? '显示名'),(window.SecurityText?.literal('租户') ?? '租户'),(window.SecurityText?.literal('状态') ?? '状态'),(window.SecurityText?.literal('权限版本') ?? '权限版本'),(window.SecurityText?.literal('最后登录') ?? '最后登录'),(window.SecurityText?.literal('操作') ?? '操作')],rows)}`;}
 if(selectedView==='roles'){data=await api('/roles');if(sequence!==renderSequence)return;rows=data.map(x=>`<tr><td>${esc(x.code)}</td><td>${esc(x.name)}</td><td>${esc(x.description)}</td><td>${x.enabled?'<span class="badge">Enabled</span>':'<span class="badge off">Disabled</span>'}</td><td><button class="secondary" onclick="openRolePermissions('${encodeSegment(x.code)}${window.SecurityText?.literal("')\">权限配置</button> <button class=\"secondary\" onclick=\"toggleRole('") ?? "')\">权限配置</button> <button class=\"secondary\" onclick=\"toggleRole('"}${encodeSegment(x.code)}',${!x.enabled})">${x.enabled?(window.SecurityText?.literal('禁用') ?? '禁用'):(window.SecurityText?.literal('启用') ?? '启用')}</button></td></tr>`);document.querySelector('#content').innerHTML=`${window.SecurityText?.literal("<div class=\"toolbar\"><button class=\"primary\" onclick=\"createRole()\">新增角色</button></div>") ?? "<div class=\"toolbar\"><button class=\"primary\" onclick=\"createRole()\">新增角色</button></div>"}${table([(window.SecurityText?.literal('编码') ?? '编码'),(window.SecurityText?.literal('名称') ?? '名称'),(window.SecurityText?.literal('说明') ?? '说明'),(window.SecurityText?.literal('状态') ?? '状态'),(window.SecurityText?.literal('操作') ?? '操作')],rows)}`;}
 if(selectedView==='systems'){data=await api('/systems');if(sequence!==renderSequence)return;rows=data.map(x=>`<tr><td>${esc(x.code)}</td><td>${esc(x.name)}</td><td>${esc(x.description)}</td><td>${x.enabled?'<span class="badge">Enabled</span>':'<span class="badge off">Disabled</span>'}</td><td>${esc(x.resourceVersion||'')}</td><td>${esc(x.manifestHash||'')}</td><td><button class="secondary" onclick="toggleSystem('${encodeSegment(x.code)}',${!x.enabled})">${x.enabled?(window.SecurityText?.literal('禁用') ?? '禁用'):(window.SecurityText?.literal('启用') ?? '启用')}</button></td></tr>`);document.querySelector('#content').innerHTML=table([(window.SecurityText?.literal('编码') ?? '编码'),(window.SecurityText?.literal('名称') ?? '名称'),(window.SecurityText?.literal('说明') ?? '说明'),(window.SecurityText?.literal('状态') ?? '状态'),(window.SecurityText?.literal('资源版本') ?? '资源版本'),'Manifest Hash',(window.SecurityText?.literal('操作') ?? '操作')],rows);}
 if(selectedView==='resources'){data=await api('/resources');if(sequence!==renderSequence)return;const groups=new Map();for(const item of data.filter(x=>!x.deprecated)){if(!groups.has(item.systemCode))groups.set(item.systemCode,[]);groups.get(item.systemCode).push(item);}document.querySelector('#content').innerHTML=[...groups.entries()].map(([system,items])=>collapsibleTreeHtml(system,items,item=>'<div class="resource-tree-row"><span><strong>'+esc(item.name||item.code)+'</strong><br/><small>'+esc(item.code)+' · '+esc(item.type)+'</small></span><small>'+(item.enabled?(window.SecurityText?.literal('启用') ?? '启用'):(window.SecurityText?.literal('禁用') ?? '禁用'))+'</small></div>',null)).join('')||(window.SecurityText?.literal('<div class="muted">暂无权限资源，请完成系统资源同步后刷新。</div>') ?? '<div class="muted">暂无权限资源，请完成系统资源同步后刷新。</div>');}
 if(selectedView==='clients'){data=await api('/clients');if(sequence!==renderSequence)return;rows=data.map(x=>`<tr><td>${esc(x.clientId)}</td><td>${esc(x.displayName)}</td><td>${esc(x.clientType)}</td><td>${esc(x.scopesJson)}</td><td>${x.enabled?'<span class="badge">Enabled</span>':'<span class="badge off">Disabled</span>'}</td><td><button class="secondary" onclick="toggleClient('${encodeSegment(x.clientId)}',${!x.enabled})">${x.enabled?(window.SecurityText?.literal('禁用') ?? '禁用'):(window.SecurityText?.literal('启用') ?? '启用')}</button></td></tr>`);document.querySelector('#content').innerHTML=table(['Client ID',(window.SecurityText?.literal('名称') ?? '名称'),(window.SecurityText?.literal('类型') ?? '类型'),'Scopes',(window.SecurityText?.literal('状态') ?? '状态'),(window.SecurityText?.literal('操作') ?? '操作')],rows);}
 if(selectedView==='migrations'){data=await api('/users/migrate/bindings');if(sequence!==renderSequence)return;rows=data.map(x=>`<tr><td>${esc(x.systemCode)}</td><td>${esc(x.localUserId)}</td><td>${esc(x.iamUserId)}</td><td>${esc(x.status)}</td><td>${esc(x.reason||'')}</td><td>${x.status==='Active'?`<button class="secondary" onclick="rollbackBinding('${x.id}${window.SecurityText?.literal("')\">回滚绑定</button>") ?? "')\">回滚绑定</button>"}`:''}</td></tr>`);document.querySelector('#content').innerHTML=`${window.SecurityText?.literal("<div class=\"toolbar\"><button class=\"primary\" onclick=\"createBinding()\">新增绑定</button></div>") ?? "<div class=\"toolbar\"><button class=\"primary\" onclick=\"createBinding()\">新增绑定</button></div>"}${table([(window.SecurityText?.literal('系统') ?? '系统'),(window.SecurityText?.literal('本地用户') ?? '本地用户'),(window.SecurityText?.literal('IAM 用户') ?? 'IAM 用户'),(window.SecurityText?.literal('状态') ?? '状态'),(window.SecurityText?.literal('原因') ?? '原因'),(window.SecurityText?.literal('操作') ?? '操作')],rows)}`;}
 if(selectedView==='audit'){data=await api('/audit');if(sequence!==renderSequence)return;rows=data.map(x=>`<tr><td>${esc(x.createdAt)}</td><td>${esc(x.action)}</td><td>${esc(x.objectType)}</td><td>${esc(x.objectId)}</td><td>${esc(x.operatorUserId)}</td></tr>`);document.querySelector('#content').innerHTML=table([(window.SecurityText?.literal('时间') ?? '时间'),(window.SecurityText?.literal('操作') ?? '操作'),(window.SecurityText?.literal('对象类型') ?? '对象类型'),(window.SecurityText?.literal('对象') ?? '对象'),(window.SecurityText?.literal('操作者') ?? '操作者')],rows);}
 document.querySelector('#summary').textContent=`${data.length}${window.SecurityText?.literal(" 条记录") ?? " 条记录"}`;
 }catch(e){if(sequence!==renderSequence)return;document.querySelector('#error').textContent=e.message;document.querySelector('#content').textContent=(window.SecurityText?.literal('无法加载数据，请点击刷新重试。') ?? '无法加载数据，请点击刷新重试。');}finally{if(sequence===renderSequence)document.querySelector('#content').setAttribute('aria-busy','false');}}
function toggleUser(encoded, enabled) {
    const id=decodeURIComponent(encoded);
    confirmDialog(enabled?(window.SecurityText?.literal('确认启用') ?? '确认启用'):(window.SecurityText?.literal('确认禁用') ?? '确认禁用'), (enabled?(window.SecurityText?.literal('启用') ?? '启用'):(window.SecurityText?.literal('禁用') ?? '禁用'))+' '+id+'？', async()=>{
        await api('/users/'+encodeSegment(id)+'/status',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({enabled})});
        await render();
    });
}
async function editProfile(id, displayName, email, phone) {
    try {
        const user = (await api('/users')).find(item => item.id === id);
        if (!user) throw new Error((window.SecurityText?.literal('用户已不存在，请刷新。') ?? '用户已不存在，请刷新。'));
        formDialog((window.SecurityText?.literal('编辑用户资料') ?? '编辑用户资料'),[{key:'displayName',label:(window.SecurityText?.literal('显示名') ?? '显示名'),value:user.displayName},{key:'email',label:(window.SecurityText?.literal('邮箱') ?? '邮箱'),value:user.email},{key:'phone',label:(window.SecurityText?.literal('手机号') ?? '手机号'),value:user.phone}],async values=>{
            await api('/users/'+encodeSegment(id)+'/profile',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({...values,tenant:user.tenant})});
            await render();
        });
    } catch(error) { document.querySelector('#error').textContent=error.message; }
}
function toggleLockout(id) {
    formDialog((window.SecurityText?.literal('锁定 / 解锁用户') ?? '锁定 / 解锁用户'),[{key:'locked',label:(window.SecurityText?.literal('操作') ?? '操作'),value:'true',options:[{value:'true',label:(window.SecurityText?.literal('锁定 15 分钟') ?? '锁定 15 分钟')},{value:'false',label:(window.SecurityText?.literal('解除锁定') ?? '解除锁定')}]}],async values=>{
        await api('/users/'+encodeSegment(id)+'/lockout',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({locked:values.locked==='true',minutes:15})});
        await render();
    });
}
function createUser() {
    formDialog((window.SecurityText?.literal('新增用户') ?? '新增用户'), [{key:'userName',label:(window.SecurityText?.literal('用户名') ?? '用户名'),required:true}, {key:'displayName',label:(window.SecurityText?.literal('显示名') ?? '显示名')},
        {key:'password',label:(window.SecurityText?.literal('初始密码') ?? '初始密码'),type:'password',required:true,minLength:8,maxLength:128}], async values => {
        await api('/users', {method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({...values,displayName:values.displayName||values.userName})});
        await render();
    });
}
function createRole() {
    formDialog((window.SecurityText?.literal('新增角色') ?? '新增角色'), [{key:'code',label:(window.SecurityText?.literal('角色编码') ?? '角色编码'),required:true,placeholder:(window.SecurityText?.literal('如 MES_OPERATOR') ?? '如 MES_OPERATOR')},{key:'name',label:(window.SecurityText?.literal('角色名称') ?? '角色名称')}], async values => {
        await api('/roles',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({...values,name:values.name||values.code})});
        await render();
    });
}
async function bindUserRoles(id) {
    try {
        const [roles, current] = await Promise.all([api('/roles'), api('/users/'+encodeSegment(id)+'/roles')]);
        formDialog((window.SecurityText?.literal('绑定角色') ?? '绑定角色'),[{key:'roleCodes',label:(window.SecurityText?.literal('角色编码（逗号分隔，留空清除）') ?? '角色编码（逗号分隔，留空清除）'),value:current.join(',')}],async values=>{
            const roleCodes=values.roleCodes.split(',').map(code=>code.trim()).filter(Boolean);
            if(roleCodes.some(code=>!roles.some(role=>role.enabled&&role.code.toLowerCase()===code.toLowerCase()))) throw new Error((window.SecurityText?.literal('请输入已启用的角色编码。') ?? '请输入已启用的角色编码。'));
            await api('/users/'+encodeSegment(id)+'/roles',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({roleCodes})});
            await render();
        });
        document.getElementById('formDialogHint').textContent=(window.SecurityText?.literal('可选角色：') ?? '可选角色：')+roles.filter(role=>role.enabled).map(role=>role.code).join('、');
    } catch(error) { document.querySelector('#error').textContent=error.message; }
}
async function viewUserPermissions(id){try{const snapshot=await api('/users/'+encodeSegment(id)+'/permissions');alertDialog((window.SecurityText?.literal('用户权限') ?? '用户权限'), 'PermissionVersion: '+snapshot.version+'\n\n'+((snapshot.permissions||[]).join('\n')||(window.SecurityText?.literal('（无权限）') ?? '（无权限）')));}catch(e){document.querySelector('#error').textContent=e.message;}}
function resetPassword(id) {
    formDialog((window.SecurityText?.literal('重置密码') ?? '重置密码'),[{key:'password',label:(window.SecurityText?.literal('临时密码') ?? '临时密码'),type:'password',required:true,minLength:8,maxLength:128}],async values=>{
        await api('/users/'+encodeSegment(id)+'/reset-password',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(values)});
        await render();
    });
    document.getElementById('formDialogHint').textContent=(window.SecurityText?.literal('重置后需要首次改密，旧 IAM 登录和刷新凭据失效。业务端既有会话按其撤销策略处理。') ?? '重置后需要首次改密，旧 IAM 登录和刷新凭据失效。业务端既有会话按其撤销策略处理。');
}
async function setSystemAccess(id) {
    try {
        const systems=await api('/systems');
        if(!systems.length) throw new Error((window.SecurityText?.literal('暂无已注册系统，请先完成系统接入。') ?? '暂无已注册系统，请先完成系统接入。'));
        formDialog((window.SecurityText?.literal('系统访问') ?? '系统访问'),[{key:'system',label:(window.SecurityText?.literal('系统') ?? '系统'),value:systems[0].code,options:systems.map(system=>({value:system.code,label:system.name+'（'+system.code+'）'}))},
            {key:'enabled',label:(window.SecurityText?.literal('操作') ?? '操作'),value:'true',options:[{value:'true',label:(window.SecurityText?.literal('授予访问') ?? '授予访问')},{value:'false',label:(window.SecurityText?.literal('撤销访问') ?? '撤销访问')}]}],async values=>{
            await api('/users/'+encodeSegment(id)+'/system-access/'+encodeSegment(values.system),{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({enabled:values.enabled==='true'})});
            await render();
        });
    } catch(error) { document.querySelector('#error').textContent=error.message; }
}
function toggleRole(encoded, enabled) {
    const id=decodeURIComponent(encoded);
    confirmDialog(enabled?(window.SecurityText?.literal('确认启用') ?? '确认启用'):(window.SecurityText?.literal('确认禁用') ?? '确认禁用'), (enabled?(window.SecurityText?.literal('启用') ?? '启用'):(window.SecurityText?.literal('禁用') ?? '禁用'))+' '+id+'？', async()=>{
        await api('/roles/'+encodeSegment(id)+'/status',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({enabled})});
        await render();
    });
}
function toggleSystem(encoded, enabled) {
    const id=decodeURIComponent(encoded);
    confirmDialog(enabled?(window.SecurityText?.literal('确认启用') ?? '确认启用'):(window.SecurityText?.literal('确认禁用') ?? '确认禁用'), (enabled?(window.SecurityText?.literal('启用') ?? '启用'):(window.SecurityText?.literal('禁用') ?? '禁用'))+' '+id+'？', async()=>{
        await api('/systems/'+encodeSegment(id)+'/status',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({enabled})});
        await render();
    });
}
function toggleClient(encoded, enabled) {
    const id=decodeURIComponent(encoded);
    confirmDialog(enabled?(window.SecurityText?.literal('确认启用') ?? '确认启用'):(window.SecurityText?.literal('确认禁用') ?? '确认禁用'), (enabled?(window.SecurityText?.literal('启用') ?? '启用'):(window.SecurityText?.literal('禁用') ?? '禁用'))+' '+id+'？', async()=>{
        await api('/clients/'+encodeSegment(id)+'/status',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({enabled})});
        await render();
    });
}
function createBinding() {
    formDialog((window.SecurityText?.literal('新增迁移绑定') ?? '新增迁移绑定'),[{key:'systemCode',label:(window.SecurityText?.literal('系统编码') ?? '系统编码'),required:true},{key:'localUserId',label:(window.SecurityText?.literal('本地用户 ID') ?? '本地用户 ID'),required:true},{key:'iamUserId',label:(window.SecurityText?.literal('IAM 用户 ID') ?? 'IAM 用户 ID'),required:true},{key:'reason',label:(window.SecurityText?.literal('迁移原因') ?? '迁移原因')}],async values=>{
        await api('/users/migrate/bindings',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(values)});
        await render();
    });
}
function rollbackBinding(id) {
    formDialog((window.SecurityText?.literal('确认回滚绑定') ?? '确认回滚绑定'),[{key:'reason',label:(window.SecurityText?.literal('回滚原因') ?? '回滚原因'),required:true}],async values=>{
        await api('/users/migrate/bindings/'+encodeSegment(id)+'/rollback',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(values)});
        await render();
    });
}
function formDialog(title, fields, onSubmit) {
    const dialog = document.getElementById('formDialog');
    const error = document.getElementById('formDialogError');
    const ok = document.getElementById('formDialogOk');
    const cancel = document.getElementById('formDialogCancel');
    document.getElementById('formDialogTitle').textContent = title;
    document.getElementById('formDialogHint').textContent = '';
    error.textContent = '';
    document.getElementById('formDialogFields').innerHTML = fields.map(field => {
        const attrs = ' class="form-input" id="fld_' + esc(field.key) + '" aria-describedby="formDialogError" ' + (field.required ? 'required' : '') + (field.readOnly ? ' readonly' : '');
        let control;
        if (field.type === 'textarea') {
            control = '<textarea' + attrs + '>' + esc(field.value ?? '') + '</textarea>';
        } else if (field.options) {
            control = '<select' + attrs + '>' + field.options.map(option => '<option value="' + esc(option.value) + '"' + (String(field.value) === String(option.value) ? ' selected' : '') + '>' + esc(option.label) + '</option>').join('') + '</select>';
        } else {
            control = '<input' + attrs + ' type="' + esc(field.type || 'text') + '" value="' + esc(field.value ?? '') + '" placeholder="' + esc(field.placeholder || '') + '" autocomplete="' + (field.type === 'password' ? 'new-password' : 'off') + '" />';
        }
        return '<label class="form-field"><span class="form-label">' + esc(field.label) + (field.required ? (window.SecurityText?.literal('（必填）') ?? '（必填）') : '') + '</span>' + control + '</label>';
    }).join('');
    const setBusy = busy => {
        dialog.dataset.busy = String(busy);
        dialog.setAttribute('aria-busy', String(busy));
        ok.disabled = busy; cancel.disabled = busy;
        ok.textContent = busy ? (window.SecurityText?.literal('保存中…') ?? '保存中…') : (window.SecurityText?.literal('确定') ?? '确定');
        dialog.querySelectorAll('input,select,textarea').forEach(control => control.disabled = busy);
    };
    setBusy(false);
    const submit = async event => {
        event?.preventDefault();
        if (dialog.dataset.busy === 'true') return;
        const values = {};
        error.textContent = '';
        for (const field of fields) {
            const input = document.getElementById('fld_' + field.key);
            input.removeAttribute('aria-invalid');
            const value = field.type === 'password' ? input.value : input.value.trim();
            if (field.maxLength && value.length > field.maxLength) {
                error.textContent = field.label + (window.SecurityText?.literal('最多 ') ?? '最多 ') + field.maxLength + (window.SecurityText?.literal(' 个字符') ?? ' 个字符');
                input.setAttribute('aria-invalid','true'); input.focus(); return;
            }
            if (field.required && !value) {
                error.textContent = field.label + (window.SecurityText?.literal('不能为空') ?? '不能为空');
                input.setAttribute('aria-invalid', 'true'); input.focus(); return;
            }
            if (field.minLength && value.length < field.minLength) {
                error.textContent = field.label + (window.SecurityText?.literal('至少 ') ?? '至少 ') + field.minLength + (window.SecurityText?.literal(' 位') ?? ' 位');
                input.setAttribute('aria-invalid', 'true'); input.focus(); return;
            }
            values[field.key] = value;
        }
        setBusy(true);
        try { await onSubmit(values); dialog.close(); }
        catch (failure) { error.textContent = failure.message || (window.SecurityText?.literal('保存失败，请重试。') ?? '保存失败，请重试。'); }
        finally { setBusy(false); }
    };
    document.getElementById('securityForm').onsubmit = submit;
    ok.onclick = submit;
    cancel.onclick = () => dialog.close();
    dialog.oncancel = event => { if (dialog.dataset.busy === 'true') event.preventDefault(); };
    dialog.showModal();
}
function confirmDialog(title, message, onOk) {
    const dialog = document.getElementById('confirmDialog');
    const ok = document.getElementById('confirmDialogOk');
    const cancel = document.getElementById('confirmDialogCancel');
    const error = document.getElementById('confirmDialogError');
    document.getElementById('confirmDialogTitle').textContent = title;
    document.getElementById('confirmDialogMessage').textContent = message;
    error.textContent = ''; ok.disabled = false; cancel.disabled = false; dialog.dataset.busy = 'false';
    ok.onclick = async () => {
        if (dialog.dataset.busy === 'true') return;
        dialog.dataset.busy = 'true'; ok.disabled = true; cancel.disabled = true; ok.textContent = (window.SecurityText?.literal('处理中…') ?? '处理中…');
        try { await onOk?.(); dialog.close(); }
        catch (failure) { error.textContent = failure.message || (window.SecurityText?.literal('操作失败，请重试。') ?? '操作失败，请重试。'); }
        finally { dialog.dataset.busy = 'false'; ok.disabled = false; cancel.disabled = false; ok.textContent = (window.SecurityText?.literal('确定') ?? '确定'); }
    };
    cancel.onclick = () => dialog.close();
    dialog.oncancel = event => { if (dialog.dataset.busy === 'true') event.preventDefault(); };
    dialog.showModal(); cancel.focus();
}
function alertDialog(title, message) {
    document.getElementById('alertDialogTitle').textContent = title;
    document.getElementById('alertDialogMessage').textContent = message;
    const dialog = document.getElementById('alertDialog');
    document.getElementById('alertDialogOk').onclick = () => dialog.close();
    dialog.showModal();
}
let editingRoleCode='';
function toggleAllPermissions(){rolePermAllSelected=document.getElementById('permissionAll').checked;renderRolePermissionTree(document.getElementById('permissionSearch').value.trim().toLowerCase());}
function saveRolePermissions(){
    const dialog=document.getElementById('permissionDialog'),save=document.getElementById('permissionSave');
    if(!editingRoleCode||dialog.dataset.busy==='true'||save.disabled)return;
    const changes=permissionChanges();
    if(!changes.added.length&&!changes.removed.length){closePermissionDialog();return;}
    const codes=rolePermAllSelected?['*']:[...rolePermSelected].filter(code=>code!=='*');
    confirmDialog((window.SecurityText?.literal('确认保存角色授权') ?? '确认保存角色授权'),(window.SecurityText?.literal('新增：') ?? '新增：')+(changes.added.join('、')||(window.SecurityText?.literal('无') ?? '无'))+(window.SecurityText?.literal('\n移除：') ?? '\n移除：')+(changes.removed.join('、')||(window.SecurityText?.literal('无') ?? '无'))+(window.SecurityText?.literal('\n保存后会重新计算相关用户权限并产生审计记录。') ?? '\n保存后会重新计算相关用户权限并产生审计记录。'),async()=>{
        dialog.dataset.busy='true';dialog.setAttribute('aria-busy','true');const controls=[...dialog.querySelectorAll('button,input,select')].map(element=>({element,disabled:element.disabled}));controls.forEach(item=>item.element.disabled=true);save.textContent=(window.SecurityText?.literal('保存中…') ?? '保存中…');
        try{await api('/v2/roles/'+encodeSegment(editingRoleCode)+'/permissions',{method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify({permissionCodes:codes})});rolePermOriginal=JSON.stringify(codes.sort());dialog.dataset.busy='false';closePermissionDialog();await render();}
        catch(error){document.getElementById('permissionError').textContent=error.message;throw error;}
        finally{dialog.dataset.busy='false';dialog.setAttribute('aria-busy','false');controls.forEach(item=>item.element.disabled=item.disabled);save.textContent=(window.SecurityText?.literal('保存授权') ?? '保存授权');}
    });
}
function closePermissionDialog(afterClose){const dialog=document.getElementById('permissionDialog');if(dialog.dataset.busy==='true')return;const close=()=>{dialog.close();editingRoleCode='';afterClose?.();};const current=JSON.stringify(rolePermAllSelected?['*']:[...rolePermSelected].filter(code=>code!=='*').sort());if(rolePermOriginal&&current!==rolePermOriginal)confirmDialog((window.SecurityText?.literal('放弃未保存授权') ?? '放弃未保存授权'),(window.SecurityText?.literal('权限修改尚未保存，确认放弃草稿？') ?? '权限修改尚未保存，确认放弃草稿？'),close);else close();}
document.querySelectorAll('[data-view]').forEach(b=>b.onclick=()=>{const navigate=()=>{document.querySelectorAll('[data-view]').forEach(x=>x.classList.remove('active'));b.classList.add('active');view=b.dataset.view;if(innerWidth<=768&&typeof toggleMobileSidebar==='function')toggleMobileSidebar(false);render();};if(document.getElementById('permissionDialog').open)closePermissionDialog(navigate);else navigate();});document.querySelector('#refresh').onclick=render;document.querySelector('#iamLogin').onclick=beginIamLogin;
(async()=>{try{const exchanged=await completePkceLogin();if(!token())document.querySelector('#authNotice').style.display='block';await render();if(exchanged)document.querySelector('#authNotice').style.display='none';}catch(e){document.querySelector('#error').textContent=e.message;document.querySelector('#authNotice').style.display='block';}})();

window.addEventListener('iam-credentials-cleared', () => {
    for(const key of ['industrial_access_token','industrial_refresh_token','industrial_pkce_state','industrial_pkce_verifier','industrial_login_return_url'])localStorage.removeItem(key);
    document.querySelector('.console-drawer')?.close();
    ++renderSequence;
    document.getElementById('content').textContent=(window.SecurityText?.literal('当前凭据已清除，请重新登录。') ?? '当前凭据已清除，请重新登录。');
    document.getElementById('content').setAttribute('aria-busy','false');
    document.getElementById('summary').textContent='';
    document.getElementById('authNotice').style.display='block';
});
document.getElementById('enableOwnMfa')?.addEventListener('click',()=>formDialog((window.SecurityText?.literal('验证密码并设置 MFA') ?? '验证密码并设置 MFA'),[{key:'password',label:(window.SecurityText?.literal('当前密码') ?? '当前密码'),type:'password',required:true,maxLength:128}],async values=>{
    const challenge=await api('/me/mfa/start',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(values)});
    document.getElementById('formDialog').close();
    await IamPassword.handleLogin({...challenge,mfaRequired:true});
}));
document.getElementById('logoutIam')?.addEventListener('click',async()=>{
    const button=document.getElementById('logoutIam');button.disabled=true;
    try{const response=await fetch('/platform/security/logout',{method:'POST',credentials:'include',signal:AbortSignal.timeout(10000)});window.dispatchEvent(new Event('iam-credentials-cleared'));if(!response.ok)throw new Error((window.SecurityText?.literal('本地已退出，IAM 会话撤销未确认，请重试退出。') ?? '本地已退出，IAM 会话撤销未确认，请重试退出。'));}
    catch(f){window.dispatchEvent(new Event('iam-credentials-cleared'));document.getElementById('error').textContent=f.message;}
    finally{button.disabled=false;}
});

window.addEventListener('resize',()=>{const dialog=document.getElementById('permissionDialog');if(!dialog.open||dialog.dataset.busy==='true')return;const desktop=innerWidth>=1100;if(desktop===dialog.classList.contains('permission-side-panel'))return;dialog.close();dialog.classList.toggle('permission-side-panel',desktop);document.body.classList.toggle('role-permissions-open',desktop);if(desktop)dialog.show();else dialog.showModal();});

// Non-modal desktop permission panels do not receive the native dialog cancel event.
document.addEventListener('keydown',event=>{
    const dialog=document.getElementById('permissionDialog');
    if(event.key==='Escape'&&dialog?.open&&dialog.classList.contains('permission-side-panel')
        &&!document.querySelector('#formDialog[open],#confirmDialog[open],#alertDialog[open]')) {
        event.preventDefault();closePermissionDialog();
    }
});
