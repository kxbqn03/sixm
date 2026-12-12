'use strict';
const $ = id => document.getElementById(id);
const shell=SixMMenu.createShell($('app'));
const ui = { building: null, model: null, selected: null, filter: 'all', pending: false, visible: [], setupKey: null, nameError: '' };
const modeName = mode => mode === 'story' ? '故事模式' : mode === 'free' ? '自由漫游' : '多人联机';
const txt = (id,v) => { $(id).textContent = v || ''; };
const hide = (id,v) => { $(id).hidden = v; };
function validCharacterName(raw) {
  const value=raw.trim();
  return /^[A-Za-z0-9][A-Za-z0-9 _-]{1,14}[A-Za-z0-9]$/.test(value) && !value.includes('  ') && !/^(player|unnamed)$/i.test(value);
}
function nameFeedback() {
  if(!ui.model?.setup)return;
  txt('nameFeedback',ui.nameError || ui.model.setup.note || '');
  $('character').setAttribute('aria-invalid',String(!!(ui.nameError || /taken|required|valid/i.test(ui.model.setup.note || ''))));
}
const actions=SixMMenu.createActions({
  onBusy(value){ui.pending=value;buttons();},
  onError(route,message){
    if(route==='name' && ui.model?.setup){ui.nameError=message;nameFeedback();}
    else txt('status',message);
  },
});
const action=(route,data)=>actions.run(route,data,{interrupt:route==="close"||route==="back"});
function guide(open) {
  if(!ui.model)return;
  if(open) shell.push('guide');
  else shell.back();
  render();
}
function back() {
  if(shell.current()==='guide'){guide(false);return;}
  void action(ui.model?.setup?'back':'close');
}
function active() { return ui.visible.find(s => s.id === ui.selected); }
function buttons() {
  const s = active(), m = ui.model;
  $('join').disabled = ui.pending || !s || !s.compatible || m.joining;
  $('switchMode').disabled = ui.pending;
  $('refresh').disabled = ui.pending || !m || m.reading;
  $('saveName').disabled = ui.pending || !!m?.joining;
  $('character').readOnly = !!m?.joining;
}
function renderSelection() {
  const m=ui.model; if(!m)return;
  for(const row of $('list').children){
    const selected=row.dataset.server===ui.selected;
    row.classList.toggle('selected',selected);
    row.setAttribute('aria-pressed',String(selected));
  }
  const s=active();
  txt('serverMode',s?modeName(s.mode):'房间目录');
  txt('serverName',s?.name||'选择一个房间');
  txt('serverDescription',s?.description|| (s?'点「加入房间」进入下一步。':'看看谁在线，确认模式，然后挑个地方开玩。'));
  txt('serverStatus',s ? (s.compatible?'协议一致':'协议不一致') : '');
  txt('population',s ? s.players+' / '+s.capacity+' 人' : '');
  $('fill').style.width=(s&&s.capacity>0?Math.min(100,100*s.players/s.capacity):0)+'%';
  const tags=$('tags');tags.replaceChildren();for(const tag of s?.tags||[]){const t=document.createElement('span');t.textContent=tag;tags.append(t);}
  const switchNeeded = s && s.mode !== 'other' && s.mode!==m.mode;
  const showSwitch=switchNeeded && m.confirm===s.id;
  hide('switchMode', !showSwitch);
  hide('switchHint', !switchNeeded);
  const modeNow=m.joining?'连接中… ':showSwitch?'需要切换模式 ':switchNeeded?'确认切换模式 ':'加入房间 ';
  $('join').firstChild.nodeValue=modeNow;
  hide('join', !!showSwitch);
  buttons();
}
function render() {
  const m = ui.model; if (!m) return;
  const q = $('search').value.trim().toLocaleLowerCase();
  ui.visible = m.servers.filter(s => (ui.filter === 'all' || s.mode === ui.filter) &&
    (!q || [s.name, s.description, ...s.tags, modeName(s.mode)].join(' ').toLocaleLowerCase().includes(q)));
  const sort = $('sort').value;
  if (sort === 'name') ui.visible.sort((a,b) => a.name.localeCompare(b.name));
  if (sort === 'players') ui.visible.sort((a,b) => b.players - a.players || a.name.localeCompare(b.name));
  if (!active()) ui.selected = ui.visible[0]?.id || null;
  const list = $('list'), prev = list.scrollTop, focus = document.activeElement?.dataset?.server;
  list.replaceChildren();
  for (const s of ui.visible) {
    const btn = document.createElement('button'); btn.type='button'; btn.dataset.server=s.id;
    btn.className='row' + (s.id===ui.selected?' selected':''); btn.setAttribute('aria-pressed',String(s.id===ui.selected));
    const icon=document.createElement('span'); icon.className='type '+s.mode;icon.textContent=s.mode==='story'?'◇':'◈'; icon.setAttribute('aria-hidden','true');
    const meta=document.createElement('span'), title=document.createElement('strong'), mode=document.createElement('small');
    title.textContent=s.name; mode.textContent=s.compatible?modeName(s.mode):'协议不一致';meta.append(title,mode);
    const count=document.createElement('span');count.className='occupancy';count.textContent=s.players+' / '+s.capacity;
    btn.append(icon,meta,count);
    btn.onclick=()=> {ui.selected=s.id;renderSelection();};
    btn.onfocus=()=>{
      if(document.documentElement.dataset.sixmInput!=='pad'||ui.selected===s.id)return;
      ui.selected=s.id;renderSelection();
    };
    list.append(btn);
  }
  list.scrollTop=prev;
  if (focus) Array.from(list.children).find(b=>b.dataset.server===focus)?.focus({preventScroll:true});
  hide('empty', ui.visible.length!==0);
  txt('emptyTitle',m.reading?'正在检查房间目录…':m.error&&!m.servers.length?'目录暂时不可用':m.servers.length?'没有匹配的房间':'暂无房间');
  txt('emptyCopy',m.reading?'房间列表马上就出来。':m.error&&!m.servers.length?'点刷新再试一次。':m.servers.length?'换个模式，或者清掉搜索词。':'过一会儿刷新看看。');
  renderSelection();
  txt('modeNow',modeName(m.mode));
  txt('status',m.note || (m.error?'目录刷新失败，显示上次的列表。':m.reading?'正在刷新房间目录…':ui.visible.length+' / '+(m.total ?? m.servers.length)+' 个房间'));
  txt('keyHint',(m.closeKey?'按 '+m.closeKey+' 开关':'')+(m.consoleKey?' · 按 '+m.consoleKey+' 控制台':''));
  const welcome=!!m.setup;
  shell.setBase(welcome?'welcome':'directory');
  const readingGuide=shell.current()==='guide';
  $('guideOpen').setAttribute('aria-expanded',String(readingGuide));
  $('app').classList.toggle('is-welcome',welcome&&!readingGuide);
  if (welcome) {
    const setup=m.setup,target=setup.target || '',key=target || 'startup';
    txt('welcomeTitle',target?'起个角色名':'欢迎来到 SixM');
    txt('welcomeCopy',target?'起一个在「'+target+'」里别人能看到的名字。':'起一个别的玩家能看到的名字。SixM 会在这台电脑上记住它。');
    $('saveName').firstChild.nodeValue=m.joining?'正在加入... ':target?'保存名字并加入 ':'保存名字并浏览 ';
    txt('cancelName',target?'返回':'以后再说');
    txt('status',m.joining?'正在连接房间...':'名字已保存在本机，进服时会检查是否可用。');
    if(ui.setupKey!==key){
      ui.nameError='';ui.setupKey=key;$('character').value=setup.name || '';
      if(!readingGuide)$('character').focus({preventScroll:true});
    }
    nameFeedback();
  } else {ui.setupKey=null;ui.nameError='';}
  buttons();
}
window.addEventListener('message',({data})=>{
  if(data?.type==='sixm-rebinds'){
    hide('app',false);shell.setBase('rebinds');window.SixMRebinds?.show(data);return;
  }
  if (data?.type === 'sixm-directory-park') {
    window.SixMRebinds?.hide();
    window.SixMPad?.dismiss(false,false);
    hide('app',true);shell.reset();actions.reset();ui.pending=false;
    ui.model=null; ui.building=null; ui.visible=[]; ui.setupKey=null; ui.nameError='';
    return;
  }
  if (data?.type === 'sixm-directory-start') {
    ui.building={...data,servers:[]}; return;
  }
  if (data?.type === 'sixm-directory-part') {
    if(!ui.building || !Array.isArray(data.servers)) return;
    ui.building.servers.push(...data.servers);
    if(data.done){ ui.model=ui.building; ui.building=null; hide('app',false); render(); }
    return;
  }
  if(data?.type!=='sixm-directory' || !Array.isArray(data.servers))return;
  ui.model=data; hide('app',false);render();
});
document.querySelectorAll('[data-filter]').forEach(b=>b.onclick=()=>{
  ui.filter=b.dataset.filter;
  document.querySelectorAll('[data-filter]').forEach(x=>x.setAttribute('aria-pressed',String(x===b)));
  render();
});
$('search').oninput=render;$('sort').onchange=render;
$('refresh').onclick=()=>action('refresh');$('native').onclick=()=>action('classic');
$('close').onclick=()=>action('close');$('cancelName').onclick=back;
$('guideOpen').onclick=()=>guide(shell.current()!=='guide');
$('settingsOpen').onclick=()=>action('settings');
$('guideBack').onclick=()=>guide(false);
$('join').onclick=()=>{const s=active();if(s)void action('join',{id:s.id});};
$('switchMode').onclick=()=>{const s=active();if(s)void action('switch',{id:s.id});};
$('character').oninput=()=>{
  ui.nameError='';
  $('character').setAttribute('aria-invalid','false');
  txt('nameFeedback','');
};
function submitName(){
  const input=$('character');
  if(!ui.model?.setup || ui.model.joining || ui.pending)return;
  if(!validCharacterName(input.value)){
    ui.nameError='请用 3–16 个字符，不能有两个连续空格，也不能叫 Player 或 Unnamed。';
    nameFeedback();input.focus();return;
  }
  ui.nameError='';nameFeedback();
  void action('name',{name:input.value.trim()});
}
$('nameForm').onsubmit=e=>{e.preventDefault();submitName();};
$('saveName').onclick=submitName;
$('character').addEventListener('keydown',e=>{
  if(e.key==='Enter'&&!e.isComposing&&e.keyCode!==229){e.preventDefault();if(!e.repeat)submitName();}
});
window.addEventListener('keydown',e=>{
  if(!ui.model||e.repeat||shell.current()==='rebinds')return;
  if(e.key==='Escape'){e.preventDefault();back();return;}
  if(e.key.toUpperCase()===(ui.model.closeKey || 'F7').toUpperCase()){e.preventDefault();void action('close');return;}
  if(shell.current()==='guide'||ui.model.setup||SixMMenu.editable(e.target))return;
  if(e.key==='ArrowDown'||e.key==='ArrowUp'){
    if(!ui.visible.length)return;
    e.preventDefault();
    const i=ui.visible.findIndex(s=>s.id===ui.selected);
    ui.selected=ui.visible[(i+(e.key==='ArrowDown'?1:-1)+ui.visible.length)%ui.visible.length].id;render();
    Array.from($('list').children).find(b=>b.dataset.server===ui.selected)?.scrollIntoView({block:'nearest'});
  } else if(e.key==='Enter' && e.target.tagName!=='BUTTON' && !$('join').disabled && !$('join').hidden) {
    e.preventDefault();$('join').click();
  }
});


window.SixMPad?.bind($('app'),{
  preferred:()=>ui.model?.setup?$('character'):$('list').querySelector('.selected'),
  keyboard:el=>({nameOnly:el===$('character')}),
  back,
  handle(control,active){
    if(!ui.model||shell.current()==='rebinds')return true;if(control==='back')return false;
    if(control==='tertiary'){guide(shell.current()!=='guide');return true;}
    if(shell.current()==='guide'){
      if(control==='up'||control==='down')$('guide').scrollBy(0,control==='down'?78:-78);
      else if(control==='accept')guide(false);
      return true;
    }
    if(control==='secondary'&&!ui.model.setup){$('settingsOpen').click();return true;}
    if(!ui.model.setup&&(control==='up'||control==='down')&&
        (active?.dataset?.server||!$('app').contains(active)||active.closest('[hidden]'))){
      const rows=Array.from($('list').children);
      const index=rows.findIndex(row=>row.dataset.server===(active?.dataset?.server||ui.selected));
      const next=rows[Math.max(0,Math.min(rows.length-1,index+(control==='down'?1:-1)))];
      if(next){
        ui.selected=next.dataset.server;renderSelection();
        next.focus({preventScroll:true});next.scrollIntoView({block:'nearest'});
      }
      return true;
    }
    if(control==='accept'&&!ui.model.setup&&
        (active?.dataset?.server||!$('app').contains(active)||active.closest('[hidden]'))){
      if(ui.pending)return true;
      if(active?.dataset?.server){ui.selected=active.dataset.server;renderSelection();}
      const next=$('switchMode').hidden?$('join'):$('switchMode');
      if(!next.disabled){next.focus();next.scrollIntoView({block:'nearest'});next.click();}
      return true;
    }
    return false;
  },
});
