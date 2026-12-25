// Dependency-free offline regression check for the activity dialog's DOM logic.
// This is not a WPF/WebView2 or visual Chromium test; portal-activity-smoke.cjs
// covers the real browser where Playwright and its Chromium binary are available.
const fs=require('node:fs'), vm=require('node:vm'), path=require('node:path');
const assert=require('node:assert/strict');
const desktop=path.resolve(__dirname,'../src/MBlox.Desktop');
const ru=JSON.parse(fs.readFileSync(path.join(desktop,'Resources/ru.json')));
const en=JSON.parse(fs.readFileSync(path.join(desktop,'Resources/en.json')));
assert.deepEqual(Object.keys(ru).sort(),Object.keys(en).sort());
assert.equal(new Set(Object.values(ru)).size,Object.keys(ru).length);
const translations=Object.fromEntries(Object.keys(ru).map(k=>[ru[k],en[k]]));
const source=fs.readFileSync(path.join(desktop,'Portal/portal.js'),'utf8');
class Element {
  constructor(tag,cls='',text=''){this.tag=tag;this.className=cls;this.own=text;this.children=[];this.style={};this.attrs={};this.open=false;}
  set textContent(t){this.own=t;this.children=[];}
  get textContent(){return [this.own,...this.children.map(c=>c.textContent)].join(' ');}
  append(c){this.children.push(c);}
  replaceChildren(...c){this.own='';this.children=c;}
  get lastElementChild(){return this.children.at(-1);}
  setAttribute(a,v){this.attrs[a]=v;}
  showModal(){this.open=true;}
  close(){this.open=false;}
  find(test){return this.all(test)[0];}
  all(test){return [...(test(this)?[this]:[]),...this.children.flatMap(c=>c.all(test))];}
  querySelector(q){return this.find(e=>e.tag===q);}
}
const document={body:new Element('body'),documentElement:{lang:'ru'}};
const node=(parent,tag,cls='',text='')=>{const el=new Element(tag,cls,text);parent.append(el);return el};
const context=vm.createContext({
  document,node,
  heading:(parent,label)=>{const b=node(parent,'header');node(b,'h2','',label);return b;},
  send(){},tr:t=>document.documentElement.lang==='en'?translations[t]||t:t
});
const start=source.indexOf('// Read-only playtime dashboard.');
const end=source.indexOf("window.chrome.webview.addEventListener('message', ({data}) => {");
assert.ok(start>=0&&end>start,'activity script markers missing');
vm.runInContext(source.slice(start,end),context);
const show=data=>context.showActivity(data);
const dialog=document.body.children[0];
const today='2026-03-02';
const empty={CurrentDay:today,Today:0,Total:0,Days:[{Day:today,Seconds:0}],Games:[],Recent:[]};
show(empty);
assert.equal(dialog.open,true);
assert.match(dialog.textContent,/Пока нет записанного игрового времени/);
assert.equal(dialog.find(e=>e.attrs['aria-label']==='Предыдущий месяц').disabled,true);
dialog.close();
document.documentElement.lang='en';
show({...empty,Today:900,Total:9000,
  Days:[{Day:'2026-02-28',Seconds:7200},{Day:'2026-03-01',Seconds:900},{Day:today,Seconds:900}],
  Games:[{Name:'Example <img>',Seconds:9000,Sessions:2}],
  Recent:[{Name:'Example <img>',StartedUtc:'2026-03-02T09:00:00+00:00',Seconds:1800}]
});
assert.match(dialog.textContent,/Game activity/);
assert.match(dialog.textContent,/Example <img>/);
assert.equal(dialog.all(e=>e.className==='activity-day level-1').length,1);
assert.equal(dialog.all(e=>e.className==='activity-day level-1 today').length,1);
assert.match(dialog.all(e=>e.className==='activity-metric')[1].textContent,/30 min/);
dialog.find(e=>e.attrs['aria-label']==='Previous month').onclick();
assert.match(dialog.textContent,/February 2026/i);
assert.equal(dialog.all(e=>e.className==='activity-day level-3').length,1);
assert.match(dialog.all(e=>e.className==='activity-metric')[1].textContent,/2 hr/);
dialog.find(e=>e.attrs['aria-label']==='Next month').onclick();
assert.match(dialog.textContent,/March 2026/i);
assert.equal(dialog.find(e=>e.attrs['aria-label']==='Next month').disabled,true);
show({Error:true});
assert.match(dialog.textContent,/Could not load local history/);
console.log('PASS: offline JS activity logic: RU empty/EN data, buckets, month durations and navigation, error state');
