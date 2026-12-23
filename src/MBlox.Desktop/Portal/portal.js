'use strict';
const main = document.querySelector('main'), side = document.querySelector('aside');
let current, profile, revision, words={};
function tr(value){return Object.hasOwn(words,value) ? words[value] : value;}
function node(parent, tag, cls = '', text = '') {
  const el = document.createElement(tag);
  el.className = cls;
  el.textContent = text;
  parent.append(el);
  return el;
}
function send(Action, Index = -1, Query = null) {
  window.chrome.webview.postMessage({Revision:revision, Action, Index, Query});
}
function button(parent, label, action, index, cls = '', hint = label) {
  const b = node(parent, 'button', cls, label);
  b.title = hint;
  b.setAttribute('aria-label', hint);
  b.onclick = () => send(action, index);
  b.dataset.key = action + index;
  return b;
}
function heading(parent, label) {
  const row = node(parent, 'header');
  node(row, 'h2', '', label);
  return row;
}
function state(parent, text, label, action) {
  const row = node(parent, 'div', 'state');
  node(row, 'span', '', text);
  if (label) button(row, label, action, -1, 'soft');
}
function session(parent, s, page, pins = [], onlyFavorites = false) {
  if (!s) return state(parent, tr('Проверяем подключение к Roblox…'));
  if (s.State === 'AuthRequired')
    return state(parent, (s.Issue ? s.Issue + '. ' : '') + [tr('Войдите в Roblox, чтобы увидеть друзей.'), '', tr('Войдите, чтобы открыть свой аватар.')][page], tr('Войти в Roblox'), 'login');
  if (s.State === 'Offline')
    return state(parent, s.Issue || tr('Сессия WebView2 недоступна.'), tr('Повторить'), 'refresh');
  if (s.Issue) node(parent,'small','empty',s.Issue);
  if (s.State === 'Empty')
    return state(parent, [tr('Список друзей пуст.'), '', tr('На аватаре нет предметов.')][page]);
  const favorites = new Set(pins);
  const items = s.Items.map((item,i)=>({item,i}));
  function render(rows, label) {
    if (!rows.length) return;
    if (label) node(parent,'h3','group-title',label);
    const list=node(parent,'div',page ? 'tiles goods' : 'people');
    for (const {item,i} of rows) {
      const holder=page ? list : node(list,'div','friend-wrap');
      const cell=page ? node(holder,'div','item') : button(holder,'','friend',i,'person',item.Name);
      const art=node(cell,'div',item.Online?'art online':'art',item.Name.slice(0,1));
      art.dataset.kind=page?'asset':'face';
      art.dataset.id=item.Id;
      node(cell,'strong','',item.Name).title=item.Name;
      node(cell,'small','',tr(item.Detail)).title=tr(item.Detail);
      if (!page) {
        const pinned=favorites.has(item.Id);
        const label=tr(pinned?'Открепить друга':'Закрепить друга');
        const star=button(holder,pinned?'★':'☆','pin',i,'pin',label+' · '+item.Name);
        star.setAttribute('aria-pressed',String(pinned));
      }
    }
  }
  const pinned=items.filter(({item})=>favorites.has(item.Id));
  render(pinned,tr('Избранные друзья'));
  if (pinned.length && onlyFavorites) return;
  render(items.filter(({item})=>!favorites.has(item.Id)), pinned.length?tr('Остальные друзья'):'');
}
function pictures(urls) {
  if (!urls) return;
  for (const el of document.querySelectorAll('[data-kind]')) {
    const url = urls[el.dataset.kind + ':' + el.dataset.id];
    if (!url) continue;
    const img = new Image();
    img.alt = '';
    img.decoding='async';
    if (el.dataset.kind !== 'portrait') {
      img.loading='lazy';
      el.replaceChildren(img);
    } else img.onload = () => el.replaceChildren(img);
    if (el.dataset.kind === 'portrait') img.onerror = () => { el.textContent = tr('Не удалось загрузить изображение'); };
    img.src = url;
  }
}
function artwork(parent, url) {
  if (!url) return;
  const image = node(parent, 'img', 'game-art');
  image.alt = '';
  image.loading = 'lazy';
  image.decoding='async';
  image.onerror = () => image.remove();
  image.src = url;
}
// Keep only lightweight size placeholders outside the viewport.
const cards = new IntersectionObserver(entries=>{
  for (const entry of entries) {
    const tile=entry.target;
    if (!tile.isConnected) continue;
    if (entry.isIntersecting) {
      if (!tile.childElementCount) {
        tile.classList.remove('spacer');
        tile.fillCard();
      }
    } else if (tile.childElementCount && !tile.contains(document.activeElement) && !tile.querySelector(':popover-open')) {
      tile.style.setProperty('--saved-height',tile.offsetHeight+'px');
      tile.replaceChildren();
      tile.classList.add('spacer');
    }
  }
},{root:main,rootMargin:'540px 0px'});
const detail=node(document.body,'dialog','detail');
detail.setAttribute('aria-labelledby','detailTitle');
detail.oncancel=e=>{e.preventDefault();send('dismiss');};

function playerSearch(bar, draft) {
  const form=node(bar,'form','player-search');
  const input=node(form,'input');
  input.placeholder=tr('Ник или UserId');
  input.setAttribute('aria-label',input.placeholder);
  input.autocomplete='off';
  input.maxLength=21;
  input.value=draft;
  input.dataset.key='player';
  node(form,'button','',tr('Найти')).type='submit';
  form.onsubmit=e=>{
    e.preventDefault();
    if (input.value.trim()) send('lookup',-1,input.value.trim());
  };
}

function joinTools(row,index,available=true) {
  button(row,tr('Присоединиться'),'join',index,'primary').disabled=!available;
  button(row,tr('Копировать ссылку'),'link',index,'copy-link');
}

function showPanel(panel) {
  if (!panel) {
    if (detail.open) detail.close();
    detail.replaceChildren();
    return;
  }
  const oldScroll=detail.querySelector('.instances')?.scrollTop || 0;
  const focus=detail.contains(document.activeElement) ? document.activeElement.dataset.key : null;
  detail.replaceChildren();
  const bar=heading(detail,panel.Game || tr('Профиль игрока'));
  bar.querySelector('h2').id='detailTitle';
  button(bar,'↻','reloadPanel',-1,'refresh',tr('Обновить')).disabled=panel.Loading;
  button(bar,'×','dismiss',-1,'refresh',tr('Закрыть'));
  if (panel.Person) {
    const user=panel.Person;
    const bio=node(detail,'div','bio');
    const art=node(bio,'div',user.Online?'art online':'art',user.Name.slice(0,1));
    art.dataset.kind='face';
    art.dataset.id=user.Id;
    const info=node(bio,'div');
    node(info,'strong','',user.Name);
    node(info,'small','',(user.Username?'@'+user.Username+'   ·   ':'')+'UserId '+user.Id);
    const status=user.InGame && user.Detail!=='В игре' ? tr('В игре')+' · '+user.Detail : tr(user.Detail);
    node(info,'div','presence',status);
    if (user.CanJoin) joinTools(node(detail,'div','actions'),-1);
    else if (user.InGame) node(detail,'small','empty',tr('Roblox не предоставил данные для входа'));
  }
  if (panel.PlaceId) {
    const meta=node(detail,'div','actions');
    node(meta,'small','','PlaceId '+panel.PlaceId+' · '+tr('Серверы')+' '+panel.Servers.length);
    button(meta,'FastFlags · '+tr(panel.Flags || 'По умолчанию')+' ▾','serverFlags',-1,'bind');
    const quick=node(detail,'div','actions');
    button(quick,'↓ '+tr('Лучший пинг'),'join',-2,'soft').disabled=!panel.Best;
    button(quick,'↓ '+tr('Мало игроков'),'join',-3,'soft').disabled=!panel.Low;
    node(quick,'small','',tr('Среди загруженных'));
    const list=node(detail,'div','instances');
    panel.Servers.forEach((s,i)=>{
      const row=node(list,'div','instance');
      const info=node(row,'div');
      node(info,'strong','',s.Playing+' / '+s.MaxPlayers+'  ·  '+(s.Ping==null?'—':s.Ping+' ms'));
      node(info,'small','',s.Id.slice(0,8)).title=s.Id;
      joinTools(row,i,s.Available);
    });
    if (!panel.Servers.length && !panel.Loading && !panel.Error)
      node(detail,'small','empty',tr('Нет публичных серверов'));
    if (panel.HasNext) button(detail,tr('Ещё серверы'),'moreServers',-1,'soft').disabled=panel.Loading;
  }
  if (panel.Error) node(detail,'div','notice',panel.Error);
  if (panel.Loading) node(detail,'div','notice',tr('Загружаем…'));
  if (!detail.open) detail.showModal();
  const list=detail.querySelector('.instances');
  if (list) list.scrollTop=oldScroll;
  if (focus) [...detail.querySelectorAll('[data-key]')].find(x=>x.dataset.key===focus)?.focus({preventScroll:true});
}

function library(data) {
  const bar = heading(main, tr('Избранное'));
  button(bar, '↻', 'sync', -1, 'refresh', tr('Обновить игры Roblox'));
  button(bar, tr('＋ Добавить'), 'add', -1, 'soft', tr('Создать пресет из библиотеки'));
  const synced = data.Cards.filter(card => card.Synced).length;
  if (data.FavoriteError) state(main, data.FavoriteError, tr('Повторить'), 'sync');
  else if (!synced) {
    if (data.GamesLoading) state(main, tr('Загружаем игры Roblox…'));
    else if (data.Session?.State === 'AuthRequired') {
      if (data.Page === 1) state(main, tr('Войдите для загрузки избранного.'), tr('Войти в Roblox'), 'login');
    } else if (data.Session?.State === 'Offline' && !data.Session?.Account) {
      if (data.Page === 1) state(main, data.Session.Issue, tr('Повторить'), 'sync');
    } else state(main, tr('В Roblox пока нет избранных игр. Отметьте игру звездой на сайте и обновите список.'));
  }
  let grid;
  data.Cards.forEach((card, i) => {
    if (i === 0 || i === synced) {
      if (!card.Synced) node(main, 'h3', 'presets', tr('Мои пресеты'));
      grid = node(main, 'div', 'tiles');
    }
    const tile = node(grid, 'article');
    tile.className='spacer';
    tile.style.setProperty('--caption',(card.Synced?110:142)+'px');
    if(data.Covers) tile.classList.add('with-cover');
    tile.fillCard=()=>{
    tile.style.setProperty('--ink',card.Tint);
    const launch = button(tile, '', 'play', i, 'launch', tr('Запустить ') + card.Name);
    if (data.Covers) {
      const banner = node(launch, 'div', 'cover');
      if (card.Image) artwork(banner,card.Image);
      else draw(node(banner,'canvas'),card);
      node(banner, 'span', 'play', '▶');
    }
    node(launch, 'strong', '', (data.Covers ? '' : '▶  ') + card.Name);
    button(tile,tr('Серверы'),'servers',i,'server-link');
    if (card.Synced) {
      button(tile, 'FastFlags · ' + tr(card.Config) + '  ▾', 'bind', i, 'bind', tr('Выбрать FastFlags для ') + card.Name);
      return;
    }
    button(tile,'FastFlags · '+tr(card.Config)+' ▾','bind',i,'bind');
    if (data.Notes && card.Note) node(launch, 'p', '', card.Note).title = card.Note;
    const tools = node(tile, 'footer');
    button(tools, '★', 'unstar', i, 'star', tr('Убрать из избранного'));
    node(tools, 'small', '', card.Id);
    button(tools, tr('Изменить'), 'edit', i);
    const more = node(tools, 'button', '', '•••');
    more.setAttribute('aria-label',tr('Другие действия'));
    const pop = node(tile, 'div', 'menu');
    pop.popover = 'auto';
    more.popoverTargetElement = pop;
    pop.onbeforetoggle = e => {
      if (e.newState !== 'open') return;
      const r = more.getBoundingClientRect();
      pop.style.left = Math.max(0,r.right-160) + 'px';
      pop.style.top = Math.min(innerHeight-104,r.bottom) + 'px';
    };
    button(pop, tr('Дублировать'), 'copy', i);
    button(pop, tr('Удалить'), 'remove', i);
    };
    cards.observe(tile);
  });
}
// Deterministic isometric block print for the saved PlaceId, available offline.
function draw(canvas, card) {
  canvas.width=720; canvas.height=300;
  const ctx=canvas.getContext('2d');
  ctx.scale(2,2);
  let seed = [...card.Id].reduce((n,c)=>Math.imul(n,31)+c.charCodeAt(0),13);
  function face(color, points) {
    ctx.fillStyle=color;
    ctx.beginPath();
    for (const [x,y] of points) ctx.lineTo(x,y);
    ctx.closePath(); ctx.fill();
  }
  ctx.fillStyle=card.Tint+'25';ctx.fillRect(0,0,360,150);
  for (let z=-6;z<9;z++) for(let a=-6;a<=6;a++) {
    const x=180+(2*a-z)*28, y=92+z*14;
    seed=Math.imul(seed,1664525)+1013904223|0;
    const h=(seed>>>28)*4+4;
    if (seed&4) continue;
    face(card.Tint,[[x,y-h-14],[x+27,y-h],[x,y-h+14],[x-27,y-h]]);
    face(card.Tint+'88',[[x-27,y-h],[x,y-h+14],[x,y+14],[x-27,y]]);
    face(card.Tint+'45',[[x+27,y-h],[x,y-h+14],[x,y+14],[x+27,y]]);
    if ((seed&9)===1) face('#ffffff88',[[x,y-h-14],[x+27,y-h],[x,y-h+14],[x-27,y-h]]);
  }
}
window.chrome.webview.addEventListener('message', ({data}) => {
  if (data.Copied !== undefined) {
    if (data.Revision === revision) {
      const copy=detail.querySelector('[data-key="link'+data.Copied+'"]');
      if (copy) copy.textContent=tr('Скопировано');
    }
    return;
  }
  if (data.PortraitUnavailable) {
    const portrait=main.querySelector('.portrait');
    if (revision===data.Revision && portrait && !portrait.querySelector('img'))
      portrait.textContent=tr('Изображение пока недоступно');
    return;
  }
  if (data.PictureUpdate) {
    if (revision === data.Revision) pictures(data.PictureUpdate);
    return;
  }
  words = data.Words || {};
  document.documentElement.lang=data.Language;
  side.setAttribute('aria-label',tr('Недавние'));
  document.documentElement.style.setProperty('--violet',data.Accent);
  const {Page:page, Session:s} = data;
  if (current!==page && !matchMedia('(prefers-reduced-motion: reduce)').matches)
    main.animate([{opacity:.55,transform:'translateY(4px)'},{opacity:1,transform:'none'}],{duration:160,easing:'ease-out'});
  const draft=profile===data.Profile ? main.querySelector('.player-search input')?.value || '' : '';
  const same = current === page && profile === data.Profile;
  const top = main.scrollTop, recentTop = side.scrollTop;
  profile = data.Profile;
  const focus = document.activeElement.dataset.key;
  const scroll = [...main.querySelectorAll('.people')].map(row=>row.scrollLeft);
  current = page; revision = data.Revision;
  cards.disconnect();
  main.replaceChildren(); side.replaceChildren();
  side.hidden = page !== 0;
  main.style.setProperty('--width', [276,216,172][data.Density]+'px');
  document.documentElement.style.setProperty('--radius', data.Radius+'px');
  if (page === 0) {
    const bar = heading(main, tr('Друзья'));
    playerSearch(bar,draft);
    if (s?.Account) node(bar,'small','','@'+s.Account);
    button(bar, '↻', 'refresh', -1, 'refresh',tr('Обновить статусы'));
    if (data.Pins?.length && s?.Items.some(x=>data.Pins.includes(x.Id))) {
      const filter=button(bar,tr(data.OnlyFavorites?'Все друзья':'Только избранные'),'filterFriends',-1,'soft');
      filter.setAttribute('aria-pressed',String(data.OnlyFavorites));
    }
    session(main,s,page,data.Pins || [],data.OnlyFavorites);
    heading(side, tr('Недавние'));
    if (data.RecentError) node(side,'small','empty',data.RecentError);
    else if (!data.History.length) node(side,'small','empty',data.GamesLoading?tr('Загружаем…'):tr('Пока нет запусков.'));
    data.History.forEach((visit,i) => {
      const b = button(side,'','recent',i,'visit',visit.Name+' · '+tr(visit.Config));
      const icon = node(b,'span','game-icon',visit.Name.slice(0,1));
      artwork(icon,visit.Image);
      const caption = node(b,'span','caption');
      node(caption,'strong','',visit.Name);
      node(caption,'small','',visit.When);
    });
  }
  if (page < 2) library(data);
  if (page === 2) {
    const bar = heading(main,tr('Аватар'));
    if (s?.Account) node(bar,'small','','@'+s.Account);
    if (s?.Avatar) {
      button(bar,tr('Открыть редактор'),'avatar',-1,'soft');
      button(bar,'↻','refresh',-1,'refresh',tr('Обновить аватар'));
      const view=node(main,'div','avatar-view');
      const portrait=node(view,'div','portrait',tr('Загружаем образ…'));
      portrait.dataset.kind='portrait'; portrait.dataset.id=s.Avatar;
      const wardrobe=node(view,'section','wardrobe');
      node(wardrobe,'h3','',tr('На аватаре'));
      session(wardrobe,s,page);
    }
    else session(main,s,page);
  }
  showPanel(data.Panel);
  pictures(data.Pictures);
  if (!same) {main.scrollTop=0; side.scrollTop=0;}
  else {
    main.scrollTop = top; side.scrollTop = recentTop;
    main.querySelectorAll('.people').forEach((row,i)=>row.scrollLeft=scroll[i] || 0);
    if (focus) [...document.querySelectorAll('[data-key]')].find(x=>x.dataset.key===focus)?.focus({preventScroll:true});
  }
});
