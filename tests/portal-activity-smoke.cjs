// Optional offline UI smoke test. Run with Playwright available on NODE_PATH,
// and set CHROMIUM_PATH if using a system Chromium instead of its bundled one.
const assert=require('node:assert/strict');
const fs=require('node:fs');
const path=require('node:path');
const {pathToFileURL}=require('node:url');
const {chromium}=require('playwright');
const desktop=path.resolve(__dirname,'../src/MBlox.Desktop');
const ru=JSON.parse(fs.readFileSync(path.join(desktop,'Resources/ru.json')));
const en=JSON.parse(fs.readFileSync(path.join(desktop,'Resources/en.json')));
const words=Object.fromEntries(Object.keys(ru).map(k=>[ru[k],en[k]]));
(async()=>{
  const browser=await chromium.launch({
    ...(process.env.CHROMIUM_PATH?{executablePath:process.env.CHROMIUM_PATH}:{}),
    args:['--no-sandbox','--disable-dev-shm-usage']
  });
  try {
    const page=await browser.newPage({viewport:{width:950,height:650},timezoneId:'America/New_York'});
    const errors=[];
    page.on('pageerror',error=>errors.push(error.message));
    await page.addInitScript(()=>{
      let callback;
      window.chrome.webview={
        postMessage(value){window.lastCommand=value;},
        addEventListener(event,handler){if(event==='message') callback=handler;}
      };
      window.receiveHost=data=>callback({data});
    });
    await page.goto(pathToFileURL(path.join(desktop,'Portal/index.html')).href);
    const host=data=>page.evaluate(value=>window.receiveHost(value),data);
    const base={Page:0,Session:null,Profile:0,Revision:7,Language:'ru',Accent:'#B6A1FF',Density:1,Radius:12,
      History:[],Cards:[],GamesLoading:false,Pins:[],Pictures:null};
    const today='2026-03-02';
    const empty={CurrentDay:today,Today:0,Total:0,Days:[{Day:today,Seconds:0}],Games:[],Recent:[]};
    await host(base);
    await page.getByRole('button',{name:'Активность и время'}).click();
    assert.deepEqual(await page.evaluate(()=>window.lastCommand),{Revision:7,Action:'activity',Index:-1,Query:null});
    await host({Revision:6,Activity:empty}); // ignore stale host responses
    assert.equal(await page.locator('.activity-dialog').evaluate(el=>el.open),false);
    await host({Revision:7,Activity:empty});
    const dialog=page.locator('.activity-dialog');
    assert.equal(await dialog.evaluate(el=>el.open),true);
    assert.match(await dialog.innerText(),/Пока нет записанного игрового времени/);
    assert.equal(await dialog.getByRole('button',{name:'Предыдущий месяц'}).isDisabled(),true);
    assert.ok((await dialog.locator('.activity-day.today').count())===1);
    await page.keyboard.press('Escape');
    assert.equal(await dialog.evaluate(el=>el.open),false);

    const data={...empty,Today:900,Total:9000,
      Days:[{Day:'2026-02-28',Seconds:7200},{Day:'2026-03-01',Seconds:900},{Day:today,Seconds:900}],
      Games:[{Name:'Example <img>',Seconds:9000,Sessions:2}],
      Recent:[{Name:'Example <img>',StartedUtc:'2026-03-02T09:00:00+00:00',Seconds:1800}]};
    await host({...base,Language:'en',Words:words,Revision:8});
    await page.getByRole('button',{name:'Activity & playtime'}).click();
    await host({Revision:8,Activity:data});
    assert.match(await dialog.innerText(),/Game activity/);
    assert.match(await dialog.locator('.activity-month strong').innerText(),/March 2026/i);
    assert.equal(await dialog.locator('.activity-day.today').count(),1);
    assert.equal(await dialog.locator('.activity-day.level-1').count(),2);
    assert.match(await dialog.locator('.activity-metric').nth(1).innerText(),/30 min/);
    assert.equal(await dialog.locator('img').count(),0);
    assert.match(await dialog.locator('.activity-ranked strong').innerText(),/Example <img>/);
    await dialog.getByRole('button',{name:'Previous month'}).click();
    assert.match(await dialog.locator('.activity-month strong').innerText(),/February 2026/i);
    assert.equal(await dialog.locator('.activity-day.level-3').count(),1);
    assert.match(await dialog.locator('.activity-metric').nth(1).innerText(),/2 hr/);
    assert.ok(await dialog.getByRole('button',{name:'Previous month'}).isDisabled());
    await dialog.getByRole('button',{name:'Next month'}).click();
    assert.ok(await dialog.getByRole('button',{name:'Next month'}).isDisabled());
    if (process.env.ACTIVITY_SCREENSHOT) await page.screenshot({path:process.env.ACTIVITY_SCREENSHOT});

    await host({...base,Page:1,Revision:9,Words:words,Language:'en'});
    assert.equal(await dialog.evaluate(el=>el.open),false);
    assert.deepEqual(errors,[]);
    console.log('Playtime portal: RU empty, EN data, exact date buckets, month navigation, stale revision, text escaping and close passed.');
  } finally {await browser.close();}
})().catch(err=>{console.error(err);process.exitCode=1;});
