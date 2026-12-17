'use strict';
const $ = id => document.getElementById(id);
const shell = SixMMenu.createShell($('app'));
const ui = {
  building: null,
  model: null,
  room: null,
  selected: null,
  roomSelected: null,
  roomKey: '',
  filter: 'all',
  pending: false,
  visible: [],
  setupKey: null,
  nameError: '',
  openedAt: 0,
};
const modeName = mode => mode === 'story' ? '故事模式' : mode === 'free' ? '自由漫游' : '多人联机';
const txt = (id, v) => { const el = $(id); if (el) el.textContent = v || ''; };
const hide = (id, v) => { const el = $(id); if (el) el.hidden = v; };

function validCharacterName(raw) {
  const value = raw.trim();
  return /^[A-Za-z0-9][A-Za-z0-9 _-]{1,14}[A-Za-z0-9]$/.test(value) && !value.includes('  ') && !/^(player|unnamed)$/i.test(value);
}
function nameFeedback() {
  if (!ui.model?.setup) return;
  txt('nameFeedback', ui.nameError || ui.model.setup.note || '');
  $('character').setAttribute('aria-invalid', String(!!(ui.nameError || /taken|required|valid/i.test(ui.model.setup.note || ''))));
}

const actions = SixMMenu.createActions({
  onBusy(value) { ui.pending = value; buttons(); },
  onError(route, message) {
    if (route === 'name' && ui.model?.setup) { ui.nameError = message; nameFeedback(); }
    else if (route.startsWith('room-')) { txt('roomStatus', message); }
    else { txt('status', message); }
  },
});
const action = (route, data) => actions.run(route, data, { interrupt: route === 'close' || route === 'back' });

function guide(open) {
  if (!ui.model && !ui.room) return;
  if (open) shell.push('guide');
  else shell.back();
  if (ui.room && shell.current() === 'room') renderRoom();
  else if (ui.model) render();
}
function back() {
  if (shell.current() === 'guide') { guide(false); return; }
  if (shell.current() === 'room') { void action('close'); return; }
  void action(ui.model?.setup ? 'back' : 'close');
}
function active() { return ui.visible.find(s => s.id === ui.selected); }

function buttons() {
  const s = active(), m = ui.model;
  $('join').disabled = ui.pending || !s || !s.compatible || !!m?.joining;
  $('switchMode').disabled = ui.pending;
  $('refresh').disabled = ui.pending || !m || !!m.reading;
  $('directGo').disabled = ui.pending || !!m?.joining;
  $('saveName').disabled = ui.pending || !!m?.joining;
  $('character').readOnly = !!m?.joining;
}

function renderRecent() {
  const list = ui.model?.recent || [];
  hide('recentWrap', list.length === 0);
  const row = $('recentRow');
  row.replaceChildren();
  for (const r of list) {
    const chip = document.createElement('span');
    chip.className = 'recent-chip';
    const go = document.createElement('button');
    go.type = 'button';
    go.className = 'chip-connect';
    const label = r.name && r.name !== r.addr ? `${r.name} (${r.addr})` : r.addr;
    go.textContent = label + (r.has_password ? ' [密]' : '');
    go.title = '点击填入并直连 ' + r.addr;
    go.onclick = () => {
      $('directAddr').value = r.addr;
      if (r.has_password) $('directPass').focus();
      else submitDirect();
    };
    const del = document.createElement('button');
    del.type = 'button';
    del.className = 'chip-del';
    del.textContent = '×';
    del.title = '移除记录';
    del.onclick = () => {
      void action('recent-remove', { addr: r.addr }).then(() => {
        if (ui.model?.recent) {
          ui.model.recent = ui.model.recent.filter(x => x.addr !== r.addr);
          renderRecent();
        }
      });
    };
    chip.append(go, del);
    row.append(chip);
  }
}

function renderSelection() {
  const m = ui.model; if (!m) return;
  for (const row of $('list').children) {
    const selected = row.dataset.server === ui.selected;
    row.classList.toggle('selected', selected);
    row.setAttribute('aria-pressed', String(selected));
  }
  const s = active();
  txt('serverMode', s ? modeName(s.mode) : '房间目录');
  txt('serverName', s?.name || '选择一个房间');
  txt('serverDescription', s?.description || (s ? '点击下方「加入房间」立即进入。' : '可在顶部输入框直连好友私服，或在左侧挑选大厅房间。'));
  txt('serverStatus', s ? (s.compatible ? '协议一致' : '协议版本不符') : '');
  txt('population', s ? s.players + ' / ' + s.capacity + ' 人在线' : '');
  $('fill').style.width = (s && s.capacity > 0 ? Math.min(100, 100 * s.players / s.capacity) : 0) + '%';
  const tags = $('tags'); tags.replaceChildren();
  for (const tag of s?.tags || []) {
    const t = document.createElement('span'); t.textContent = tag; tags.append(t);
  }
  const switchNeeded = s && s.mode !== 'other' && s.mode !== m.mode;
  const showSwitch = switchNeeded && m.confirm === s.id;
  hide('switchMode', !showSwitch);
  hide('switchHint', !switchNeeded);
  const joinSpan = $('join').querySelector('span');
  if (joinSpan) {
    joinSpan.textContent = m.joining ? '正在连接…' : showSwitch ? '需要切换模式' : switchNeeded ? '确认切换模式' : '加入房间';
  }
  hide('join', !!showSwitch);
  buttons();
}

function render() {
  const m = ui.model; if (!m) return;
  const q = $('search').value.trim().toLocaleLowerCase();
  ui.visible = m.servers.filter(s => (ui.filter === 'all' || s.mode === ui.filter) &&
    (!q || [s.name, s.description, ...s.tags, modeName(s.mode)].join(' ').toLocaleLowerCase().includes(q)));
  const sort = $('sort').value;
  if (sort === 'name') ui.visible.sort((a, b) => a.name.localeCompare(b.name));
  if (sort === 'players') ui.visible.sort((a, b) => b.players - a.players || a.name.localeCompare(b.name));
  if (!active()) ui.selected = ui.visible[0]?.id || null;

  const list = $('list'), prev = list.scrollTop, focus = document.activeElement?.dataset?.server;
  list.replaceChildren();
  for (const s of ui.visible) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.dataset.server = s.id;
    btn.className = 'row' + (s.id === ui.selected ? ' selected' : '');
    btn.setAttribute('aria-pressed', String(s.id === ui.selected));
    const icon = document.createElement('span');
    icon.className = 'type ' + s.mode;
    icon.textContent = s.mode === 'story' ? '◇' : '◈';
    icon.setAttribute('aria-hidden', 'true');
    const meta = document.createElement('span'), title = document.createElement('strong'), mode = document.createElement('small');
    title.textContent = s.name;
    mode.textContent = s.compatible ? modeName(s.mode) : '协议不一致';
    meta.append(title, mode);
    const count = document.createElement('span');
    count.className = 'occupancy';
    count.textContent = s.players + ' / ' + s.capacity;
    btn.append(icon, meta, count);
    btn.onclick = () => { ui.selected = s.id; renderSelection(); };
    btn.onfocus = () => {
      if (document.documentElement.dataset.sixmInput !== 'pad' || ui.selected === s.id) return;
      ui.selected = s.id; renderSelection();
    };
    list.append(btn);
  }
  list.scrollTop = prev;
  if (focus) Array.from(list.children).find(b => b.dataset.server === focus)?.focus({ preventScroll: true });

  hide('empty', ui.visible.length !== 0);
  txt('emptyTitle', m.reading ? '正在检查房间目录…' : m.error && !m.servers.length ? '大厅目录暂时不可用' : m.servers.length ? '没有匹配的房间' : '暂无公开大厅房间');
  txt('emptyCopy', m.reading ? '正在刷新房间列表…' : m.error && !m.servers.length ? '可点刷新重试，或直接用顶部直连卡片加入好友服务器。' : m.servers.length ? '请切换模式筛选或清空搜索关键词。' : '可在上方输入框直接粘贴好友的公网穿透或局域网地址直连。');

  renderRecent();
  renderSelection();

  txt('modeNow', m.connected ? `${modeName(m.mode)} · 已联机` : modeName(m.mode));
  $('sessionDot').classList.toggle('connected', !!m.connected);
  hide('backToRoom', !m.connected);
  txt('playerBadge', m.playerName || 'Player');
  txt('status', m.note || (m.error ? '大厅列表刷新失败（可直接使用顶部直连）' : m.reading ? '正在刷新房间目录…' : `已加载 ${ui.visible.length} / ${m.total ?? m.servers.length} 个公开房间`));
  txt('keyHint', (m.closeKey ? ' · ' + m.closeKey + ' 菜单' : '') + (m.consoleKey ? ' · ' + m.consoleKey + ' 控制台' : ''));

  const welcome = !!m.setup;
  shell.setBase(welcome ? 'welcome' : 'directory');
  const readingGuide = shell.current() === 'guide';
  $('guideOpen').setAttribute('aria-expanded', String(readingGuide));
  $('app').classList.toggle('is-welcome', welcome && !readingGuide);

  if (welcome) {
    const setup = m.setup, target = setup.target || '', key = target || 'startup';
    txt('welcomeTitle', target ? '起个角色名' : '欢迎来到 SixM Pro');
    txt('welcomeCopy', target ? '起一个在「' + target + '」里别人能看到的名字。' : '起一个别的玩家能看到的角色名，SixM Pro 已自动为你隔离单机与联机存档。');
    const saveSpan = $('saveName').querySelector('span');
    if (saveSpan) saveSpan.textContent = m.joining ? '正在加入...' : target ? '保存名字并加入' : '保存名字并浏览';
    txt('cancelName', target ? '返回' : '以后再说');
    txt('status', m.joining ? '正在连接房间...' : '名字已保存在本机，进服时会检查是否可用。');
    if (ui.setupKey !== key) {
      ui.nameError = ''; ui.setupKey = key; $('character').value = setup.name || '';
      if (!readingGuide) $('character').focus({ preventScroll: true });
    }
    nameFeedback();
  } else {
    ui.setupKey = null; ui.nameError = '';
  }
  buttons();
}

function fmtDist(distM, mine) {
  if (mine) return '本机';
  if (distM === null || distM === undefined) return '位置同步中';
  if (distM < 1000) return distM + ' m';
  return (distM / 1000).toFixed(1) + ' km';
}

function stateBadge(state) {
  switch (state) {
    case 'driver': return ['驾驶中', 'driver'];
    case 'passenger': return ['乘车中', 'passenger'];
    case 'dead': return ['已倒地', 'dead'];
    case 'syncing': return ['同步中', ''];
    default: return ['步行', ''];
  }
}

function pingStyle(ms) {
  if (ms === null || ms === undefined) return ['测量中', ''];
  if (ms < 80) return [`${ms} ms`, 'ok'];
  if (ms < 160) return [`${ms} ms`, 'warn'];
  return [`${ms} ms`, 'bad'];
}

function renderBookmarks(list) {
  const box = $('bmList');
  if (!box) return;
  const rows = Array.isArray(list) ? list : [];
  box.replaceChildren();
  if (!rows.length) {
    const em = document.createElement('span');
    em.className = 'bm-empty';
    em.textContent = '暂无地标收藏';
    box.append(em);
    return;
  }
  for (const bm of rows) {
    const chip = document.createElement('span');
    chip.className = 'bm-chip';
    const go = document.createElement('button');
    go.type = 'button';
    go.className = 'bm-go';
    go.textContent = bm.name;
    go.title = `传送到 (${bm.x}, ${bm.y}, ${bm.z})`;
    go.onclick = () => void action('room-bm-tp', { name: bm.name });
    const del = document.createElement('button');
    del.type = 'button';
    del.className = 'bm-del';
    del.textContent = '×';
    del.title = '移除地标';
    del.onclick = () => void action('room-bm-del', { name: bm.name }).then(res => {
      if (res?.bookmarks && ui.room) {
        ui.room.bookmarks = res.bookmarks;
        renderBookmarks(res.bookmarks);
      }
    });
    chip.append(go, del);
    box.append(chip);
  }
}

function renderRoom() {
  const r = ui.room;
  if (!r) return;
  shell.setBase('room');
  $('app').classList.remove('is-welcome');

  txt('modeNow', `${modeName(r.mode)} · 房间中`);
  $('sessionDot').classList.add('connected');
  hide('backToRoom', true);
  txt('roomMode', modeName(r.mode));
  txt('roomAddr', r.serverAddr || '127.0.0.1:30120');
  txt('roomCount', `${(r.players || []).length} 人在线`);

  const [srvPingTxt, srvCls] = pingStyle(r.serverRttMs);
  const srvPill = $('roomServerPing');
  srvPill.textContent = '服务器 ' + srvPingTxt;
  srvPill.className = 'ping-pill' + (srvCls ? ' ' + srvCls : '');
  const worldParts = [r.worldTime, r.worldWeather].filter(Boolean);
  txt('roomWorld', worldParts.length ? worldParts.join(' · ') : '世界同步中');

  const godBtn = $('roomGod');
  if (godBtn) {
    const on = !!r.godMode;
    godBtn.textContent = on ? '无敌：已开' : '无敌：关';
    godBtn.setAttribute('aria-pressed', String(on));
    godBtn.classList.toggle('god-on', on);
  }
  const fixBtn = $('roomFixCar');
  if (fixBtn) fixBtn.disabled = ui.pending || r.inVehicle === false;
  renderBookmarks(r.bookmarks);

  const players = r.players || [];
  if (!players.some(p => p.id === ui.roomSelected)) {
    const firstOther = players.find(p => !p.mine) || players[0];
    ui.roomSelected = firstOther ? firstOther.id : null;
  }

  const nextKey = JSON.stringify({ players, sel: ui.roomSelected, tpBusy: r.tpBusy });
  if (ui.roomKey !== nextKey) {
    ui.roomKey = nextKey;
    const box = $('roomPlayers');
    const prevTop = box.scrollTop;
    box.replaceChildren();
    for (const p of players) {
      const row = document.createElement('div');
      row.className = 'player-row' + (p.id === ui.roomSelected ? ' selected' : '');
      row.dataset.pid = String(p.id);
      row.onclick = () => {
        ui.roomSelected = p.id;
        ui.roomKey = '';
        renderRoom();
      };

      const av = document.createElement('div');
      av.className = 'player-avatar';
      av.textContent = (p.name || 'P').slice(0, 1).toUpperCase();

      const meta = document.createElement('div');
      meta.className = 'player-meta';
      const nm = document.createElement('div');
      nm.className = 'player-name';
      const nameSpan = document.createElement('span');
      nameSpan.textContent = p.name;
      nm.append(nameSpan);
      if (p.mine) {
        const mb = document.createElement('span');
        mb.className = 'mine-badge';
        mb.textContent = '你';
        nm.append(mb);
      } else if (p.talking) {
        const vb = document.createElement('span');
        vb.className = 'voice-badge talking';
        vb.textContent = '说话中';
        nm.append(vb);
      }
      const sub = document.createElement('div');
      sub.className = 'player-sub';
      sub.textContent = `#${p.id}  ·  距离 ${fmtDist(p.distM, p.mine)}`;
      meta.append(nm, sub);

      const [stTxt, stCls] = stateBadge(p.state);
      const st = document.createElement('span');
      st.className = 'state-tag' + (stCls ? ' ' + stCls : '');
      st.textContent = stTxt;

      const [pTxt, pCls] = pingStyle(p.rttMs);
      const pg = document.createElement('span');
      pg.className = 'ping-pill' + (pCls ? ' ' + pCls : '');
      pg.textContent = pTxt;

      const mute = document.createElement('button');
      mute.type = 'button';
      mute.className = 'mute-btn' + (p.muted ? ' muted' : '');
      mute.disabled = !!p.mine;
      mute.textContent = p.mine ? '本机' : p.muted ? '已静音' : '静音';
      mute.title = p.mine ? '' : p.muted ? '点击恢复 TA 的语音' : '点击静音 TA 的语音';
      mute.onclick = e => {
        e.stopPropagation();
        void action('room-mute', { id: p.id, mute: !p.muted }).then(res => {
          if (res?.ok && typeof res.muted === 'boolean') {
            p.muted = res.muted;
            ui.roomKey = '';
            renderRoom();
          }
          if (res?.msg) txt('roomStatus', res.msg);
        });
      };

      const tp = document.createElement('button');
      tp.type = 'button';
      tp.className = 'tp-btn';
      tp.disabled = !!p.mine || !!r.tpBusy;
      tp.textContent = p.mine ? '当前位置' : r.tpBusy ? '传送中…' : '传送到 TA';
      tp.onclick = e => {
        e.stopPropagation();
        void action('room-tp', { id: p.id });
      };

      row.append(av, meta, st, pg, mute, tp);
      box.append(row);
    }
    box.scrollTop = prevTop;
  }

  txt('status', `已连接 ${r.serverAddr || ''} · ${(r.players || []).length} 人在线`);
  txt('keyHint', r.consoleKey ? ` · ${r.consoleKey} 控制台` : '');
}

function submitDirect() {
  if (ui.pending || ui.model?.joining) return;
  const addr = $('directAddr').value.trim();
  const password = $('directPass').value;
  if (!addr) {
    txt('status', '请先粘贴或输入房间地址（例：bj.2.frp.one:35917）');
    $('directAddr').focus();
    return;
  }
  void action('direct-connect', { addr, password });
}

window.addEventListener('message', ({ data }) => {
  if (data?.type === 'sixm-rebinds') {
    hide('app', false);
    shell.setBase('rebinds');
    window.SixMRebinds?.show(data);
    return;
  }
  if (data?.type === 'sixm-room') {
    if (data.disconnected) {
      ui.room = null;
      return;
    }
    const wasHidden = $('app').hidden;
    ui.room = data;
    hide('app', false);
    if (wasHidden) ui.openedAt = performance.now();
    renderRoom();
    return;
  }
  if (data?.type === 'sixm-directory-park') {
    window.SixMRebinds?.hide();
    window.SixMPad?.dismiss(false, false);
    hide('app', true);
    shell.reset();
    actions.reset();
    ui.pending = false;
    ui.model = null;
    ui.room = null;
    ui.roomKey = '';
    ui.building = null;
    ui.visible = [];
    ui.setupKey = null;
    ui.nameError = '';
    return;
  }
  if (data?.type === 'sixm-directory-start') {
    ui.building = { ...data, servers: [] };
    return;
  }
  if (data?.type === 'sixm-directory-part') {
    if (!ui.building || !Array.isArray(data.servers)) return;
    ui.building.servers.push(...data.servers);
    if (data.done) {
      const wasHidden = $('app').hidden;
      ui.model = ui.building;
      ui.building = null;
      hide('app', false);
      if (wasHidden) ui.openedAt = performance.now();
      render();
    }
    return;
  }
  if (data?.type !== 'sixm-directory' || !Array.isArray(data.servers)) return;
  const wasHidden = $('app').hidden;
  ui.model = data;
  hide('app', false);
  if (wasHidden) ui.openedAt = performance.now();
  render();
});

document.querySelectorAll('[data-filter]').forEach(b => b.onclick = () => {
  ui.filter = b.dataset.filter;
  document.querySelectorAll('[data-filter]').forEach(x => x.setAttribute('aria-pressed', String(x === b)));
  render();
});

$('search').oninput = render;
$('sort').onchange = render;
$('refresh').onclick = () => action('refresh');
$('native').onclick = () => action('classic');
$('close').onclick = () => action('close');
$('cancelName').onclick = back;
$('guideOpen').onclick = () => guide(shell.current() !== 'guide');
$('settingsOpen').onclick = () => action('settings');
$('backToRoom').onclick = () => action('open-room');
$('guideBack').onclick = () => guide(false);
$('join').onclick = () => { const s = active(); if (s) void action('join', { id: s.id }); };
$('switchMode').onclick = () => { const s = active(); if (s) void action('switch', { id: s.id }); };

$('directGo').onclick = submitDirect;
$('directAddr').addEventListener('keydown', e => {
  if (e.key === 'Enter' && !e.isComposing && e.keyCode !== 229) { e.preventDefault(); submitDirect(); }
});
$('directPass').addEventListener('keydown', e => {
  if (e.key === 'Enter' && !e.isComposing && e.keyCode !== 229) { e.preventDefault(); submitDirect(); }
});
$('directPaste').onclick = async () => {
  try {
    const clip = (await navigator.clipboard.readText()).trim();
    if (clip) {
      $('directAddr').value = clip.split(/\r?\n/)[0].trim();
      txt('status', '已从剪贴板填入房间地址');
      $('directAddr').focus();
    }
  } catch (_) {
    $('directAddr').focus();
    txt('status', '请按 Ctrl+V 粘贴到地址框');
  }
};

$('roomClose').onclick = () => action('close');
$('roomPing').onclick = () => action('room-ping');
$('roomBrowse').onclick = () => action('room-open-browser');
$('roomSettings').onclick = () => action('settings');
$('roomClassic').onclick = () => action('classic');
$('roomFixCar').onclick = () => void action('room-fix-car').then(res => { if (res?.msg) txt('roomStatus', res.msg); });
$('roomHeal').onclick = () => void action('room-heal').then(res => { if (res?.msg) txt('roomStatus', res.msg); });
$('roomClearWanted').onclick = () => void action('room-clear-wanted').then(res => { if (res?.msg) txt('roomStatus', res.msg); });
$('roomGod').onclick = () => void action('room-god').then(res => {
  if (ui.room && typeof res?.godMode === 'boolean') {
    ui.room.godMode = res.godMode;
    renderRoom();
  }
  if (res?.msg) txt('roomStatus', res.msg);
});
$('roomTpWp').onclick = () => void action('room-tp-waypoint').then(res => { if (res?.msg) txt('roomStatus', res.msg); });
if ($('roomUnfreeze')) $('roomUnfreeze').onclick = () => void action('room-unfreeze');
if ($('roomRace')) $('roomRace').onclick = () => void action('room-race');
if ($('roomWeapon')) $('roomWeapon').onclick = () => void action('room-weapon');
$('bmSave').onclick = () => void action('room-bm-save', { name: $('bmName').value }).then(res => {
  if (res?.bookmarks && ui.room) {
    ui.room.bookmarks = res.bookmarks;
    $('bmName').value = '';
    renderBookmarks(res.bookmarks);
  }
  if (res?.msg) txt('roomStatus', res.msg);
});
$('bmName').addEventListener('keydown', e => {
  if (e.key === 'Enter' && !e.isComposing && e.keyCode !== 229) {
    e.preventDefault();
    $('bmSave').click();
  }
});
$('roomDisconnect').onclick = () => action('room-disconnect');
$('roomCopyAddr').onclick = async () => {
  const addr = ui.room?.serverAddr || '';
  if (!addr) return;
  const cmd = `connect ${addr}`;
  try {
    await navigator.clipboard.writeText(cmd);
    txt('roomStatus', '已复制：' + cmd);
  } catch (_) {
    txt('roomStatus', '请手动复制：' + cmd);
  }
};

$('character').oninput = () => {
  ui.nameError = '';
  $('character').setAttribute('aria-invalid', 'false');
  txt('nameFeedback', '');
};
function submitName() {
  const input = $('character');
  if (!ui.model?.setup || ui.model.joining || ui.pending) return;
  if (!validCharacterName(input.value)) {
    ui.nameError = '请用 3–16 个字符，不能有两个连续空格，也不能叫 Player 或 Unnamed。';
    nameFeedback();
    input.focus();
    return;
  }
  ui.nameError = '';
  nameFeedback();
  void action('name', { name: input.value.trim() });
}
$('nameForm').onsubmit = e => { e.preventDefault(); submitName(); };
$('saveName').onclick = submitName;
$('character').addEventListener('keydown', e => {
  if (e.key === 'Enter' && !e.isComposing && e.keyCode !== 229) {
    e.preventDefault();
    if (!e.repeat) submitName();
  }
});

window.addEventListener('keydown', e => {
  if (e.repeat || shell.current() === 'rebinds') return;
  if (performance.now() - ui.openedAt < 220 && (e.key === 'Home' || e.key === 'Insert' || e.key === 'Escape')) {
    e.preventDefault();
    return;
  }
  if (shell.current() === 'room' && ui.room) {
    if (e.key === 'Escape' || e.key.toUpperCase() === (ui.room.closeKey || 'HOME').toUpperCase() || e.key === 'Home') {
      e.preventDefault(); void action('close'); return;
    }
    if (e.key === 'Insert') {
      e.preventDefault(); void action('room-open-browser'); return;
    }
    const players = ui.room.players || [];
    if ((e.key === 'ArrowDown' || e.key === 'ArrowUp') && players.length) {
      e.preventDefault();
      const idx = players.findIndex(p => p.id === ui.roomSelected);
      const nextIdx = (idx + (e.key === 'ArrowDown' ? 1 : -1) + players.length) % players.length;
      ui.roomSelected = players[nextIdx].id;
      ui.roomKey = '';
      renderRoom();
      return;
    }
    if (e.key === 'Enter' && e.target.tagName !== 'BUTTON') {
      const sel = players.find(p => p.id === ui.roomSelected);
      if (sel && !sel.mine && !ui.room.tpBusy) {
        e.preventDefault();
        void action('room-tp', { id: sel.id });
      }
      return;
    }
  }
  if (!ui.model) return;
  if (e.key === 'Escape') { e.preventDefault(); back(); return; }
  if (e.key === 'Insert' && !SixMMenu.editable(e.target)) { e.preventDefault(); void action('close'); return; }
  if ((e.key.toUpperCase() === (ui.model.closeKey || 'HOME').toUpperCase() || e.key === 'Home') && !SixMMenu.editable(e.target)) {
    e.preventDefault();
    void action(ui.model.connected ? 'open-room' : 'close');
    return;
  }
  if (shell.current() === 'guide' || ui.model.setup || SixMMenu.editable(e.target)) return;
  if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    if (!ui.visible.length) return;
    e.preventDefault();
    const i = ui.visible.findIndex(s => s.id === ui.selected);
    ui.selected = ui.visible[(i + (e.key === 'ArrowDown' ? 1 : -1) + ui.visible.length) % ui.visible.length].id;
    render();
    Array.from($('list').children).find(b => b.dataset.server === ui.selected)?.scrollIntoView({ block: 'nearest' });
  } else if (e.key === 'Enter' && e.target.tagName !== 'BUTTON' && !$('join').disabled && !$('join').hidden) {
    e.preventDefault();
    $('join').click();
  }
});

window.SixMPad?.bind($('app'), {
  preferred: () => shell.current() === 'room' ? $('roomPing') : (ui.model?.setup ? $('character') : $('list').querySelector('.selected')),
  keyboard: el => ({ nameOnly: el === $('character') }),
  back,
  handle(control, activeEl) {
    if (shell.current() === 'rebinds') return true;
    if (shell.current() === 'room' && ui.room) {
      if (control === 'back') return false;
      const players = ui.room.players || [];
      if ((control === 'up' || control === 'down') && players.length) {
        const idx = players.findIndex(p => p.id === ui.roomSelected);
        const nextIdx = Math.max(0, Math.min(players.length - 1, idx + (control === 'down' ? 1 : -1)));
        ui.roomSelected = players[nextIdx].id;
        ui.roomKey = '';
        renderRoom();
        return true;
      }
      if (control === 'accept') {
        const sel = players.find(p => p.id === ui.roomSelected);
        if (sel && !sel.mine && !ui.room.tpBusy) void action('room-tp', { id: sel.id });
        return true;
      }
      if (control === 'secondary') { void action('room-ping'); return true; }
      if (control === 'tertiary') { void action('room-open-browser'); return true; }
      return false;
    }
    if (!ui.model) return true;
    if (control === 'back') return false;
    if (control === 'tertiary') { guide(shell.current() !== 'guide'); return true; }
    if (shell.current() === 'guide') {
      if (control === 'up' || control === 'down') $('guide').scrollBy(0, control === 'down' ? 78 : -78);
      else if (control === 'accept') guide(false);
      return true;
    }
    if (control === 'secondary' && !ui.model.setup) { $('settingsOpen').click(); return true; }
    if (!ui.model.setup && (control === 'up' || control === 'down') &&
      (activeEl?.dataset?.server || !$('app').contains(activeEl) || activeEl.closest('[hidden]'))) {
      const rows = Array.from($('list').children);
      const index = rows.findIndex(row => row.dataset.server === (activeEl?.dataset?.server || ui.selected));
      const next = rows[Math.max(0, Math.min(rows.length - 1, index + (control === 'down' ? 1 : -1)))];
      if (next) {
        ui.selected = next.dataset.server;
        renderSelection();
        next.focus({ preventScroll: true });
        next.scrollIntoView({ block: 'nearest' });
      }
      return true;
    }
    if (control === 'accept' && !ui.model.setup &&
      (activeEl?.dataset?.server || !$('app').contains(activeEl) || activeEl.closest('[hidden]'))) {
      if (ui.pending) return true;
      if (activeEl?.dataset?.server) { ui.selected = activeEl.dataset.server; renderSelection(); }
      const next = $('switchMode').hidden ? $('join') : $('switchMode');
      if (!next.disabled) { next.focus(); next.scrollIntoView({ block: 'nearest' }); next.click(); }
      return true;
    }
    return false;
  },
});
