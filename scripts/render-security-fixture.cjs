// Static composition for component tests. Actual Razor compilation/hosting is verified separately.
const fs = require('node:fs'), path = require('node:path');
module.exports = function (root, locale = 'zh-CN') {
  const base = path.join(root, 'src/Aneiang.Yarp.Dashboard'), shared = path.join(base, 'Views/Shared');
  let source = fs.readFileSync(path.join(root, 'src/Industrial.Gateway.Host/Views/Platform/Security.cshtml'), 'utf8');
  const styles = source.match(/@section Styles\s*\{([\s\S]*?)\n\}/)[1], scripts = source.match(/@section Scripts\s*\{([\s\S]*?)\n\}/)[1];
  source = source.replace(/^@\{[\s\S]*?\}\s*/, '').replace(/@section (Styles|Scripts)\s*\{[\s\S]*?\n\}/g, '');
  const navigation = fs.readFileSync(path.join(shared, '_ConsoleSecurityNavigation.cshtml'), 'utf8');
  const header = fs.readFileSync(path.join(shared, '_ConsoleHeader.cshtml'), 'utf8').split('<!-- Security header -->')[1].split('<!-- /Security header -->')[0];
  const zh = JSON.parse(fs.readFileSync(path.join(base,'Infrastructure/I18n/zh-CN/security.json'),'utf8'));
  const dict = Object.assign({},...fs.readdirSync(path.join(base,'Infrastructure/I18n',locale)).filter(x=>x.endsWith('.json')).map(x=>JSON.parse(fs.readFileSync(path.join(base,'Infrastructure/I18n',locale,x),'utf8'))));
  const keys = new Map(Object.entries(zh).map(([key,text])=>[text,key]));
  const pattern = new RegExp([...keys.keys()].sort((a,b)=>b.length-a.length).map(text=>text.replace(/[.*+?^${}()|[\]\\]/g,'\\$&')).join('|'),'g');
  const literal = text => locale==='en-US'?text.replace(pattern,phrase=>dict[keys.get(phrase)]??phrase):text;
  const localize = html => html.replace(/@Aneiang\.Yarp\.Dashboard\.Infrastructure\.I18n\.DashboardI18n\.SecurityLiteral\(ViewBag\.Locale, ("(?:[^"\\]|\\.)*")\)/g,(_,text)=>literal(JSON.parse(text)).replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c])));
  const config = '<script>window.__dashboard={CURRENT_LOCALE:'+JSON.stringify(locale)+',I18N:'+JSON.stringify(dict).replace(/</g,'\\u003c')+'};</script>';
  return localize('<!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Security component fixture</title>' + styles + '<body class="console-ui console-security"><div class="shell"><aside><h1>控制台</h1>' + navigation + '</aside><main>' + header + source + '</main></div>' + config + scripts + '</body></html>');
};
