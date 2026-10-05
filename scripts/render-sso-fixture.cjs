// Static component fixture; actual Razor output is checked in the real-host suite.
const fs=require('node:fs'),path=require('node:path');
module.exports=(root,locale='zh-CN')=>{
 const base=path.join(root,'src/Aneiang.Yarp.Dashboard');
 const dict=Object.assign({},...fs.readdirSync(path.join(base,'Infrastructure/I18n',locale)).filter(x=>x.endsWith('.json')).map(x=>JSON.parse(fs.readFileSync(path.join(base,'Infrastructure/I18n',locale,x),'utf8'))));
 const zh=JSON.parse(fs.readFileSync(path.join(base,'Infrastructure/I18n/zh-CN/security.json'),'utf8'));
 const keys=new Map(Object.entries(zh).map(([key,value])=>[value,key]));
 const pattern=new RegExp([...keys.keys()].sort((a,b)=>b.length-a.length).map(x=>x.replace(/[.*+?^${}()|[\]\\]/g,'\\$&')).join('|'),'g');
 const literal=x=>locale==='en-US'?x.replace(pattern,p=>dict[keys.get(p)]??p):x;
 return fs.readFileSync(path.join(root,'src/Industrial.Gateway.Host/Views/Platform/SsoLogin.cshtml'),'utf8')
  .replace(/^@\{[\s\S]*?\}\s*/,'')
  .replace(/@Aneiang\.Yarp\.Dashboard\.Infrastructure\.I18n\.DashboardI18n\.SecurityLiteral\(ViewBag\.Locale, ("(?:[^"\\]|\\.)*")\)/g,(_,text)=>literal(JSON.parse(text)).replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c])))
  .replace(/@ViewBag.Locale/g,locale).replace(/@Html.Raw\(ViewBag.AllI18nJson\?\?"\{\}"\)/g,JSON.stringify(dict).replace(/</g,'\\u003c'));
};
