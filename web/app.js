(() => {
  'use strict';

  const qs = new URLSearchParams(location.search);
  const TOKEN = qs.get('token') || '';
  const MODE = qs.get('mode') === 'panel' ? 'panel' : 'window';
  const IS_PANEL = MODE === 'panel';

  // Immediately strip `?token=` from browser URL bar / history.
  if (qs.has('token')) {
    const clean = new URLSearchParams();
    if (IS_PANEL) clean.set('mode', 'panel');
    else clean.set('mode', 'window');
    if (qs.get('theme')) clean.set('theme', qs.get('theme'));
    history.replaceState(null, '', `${location.pathname}?${clean.toString()}`);
  }

  const $ = (id) => document.getElementById(id);

  function postHost(msg) {
    try {
      if (window.ipc && typeof window.ipc.postMessage === 'function') {
        window.ipc.postMessage(String(msg));
        return true;
      }
    } catch (_) {}
    return false;
  }

  async function api(path, opts = {}) {
    const headers = Object.assign({}, opts.headers || {});
    if (TOKEN) headers['Authorization'] = `Bearer ${TOKEN}`;
    let body = opts.body;
    if (body !== undefined && typeof body !== 'string') {
      headers['Content-Type'] = 'application/json';
      body = JSON.stringify(body);
    }
    const resp = await fetch(path, { method: opts.method || 'GET', headers, body });
    const text = await resp.text();
    let data = {};
    try { data = text ? JSON.parse(text) : {}; } catch (_) { data = { raw: text }; }
    if (!resp.ok) {
      throw new Error(data.error || data.message || `HTTP ${resp.status}`);
    }
    return data;
  }

  function esc(s) {
    return String(s ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function fmtRate(bps) {
    const v = Number(bps) || 0;
    if (v < 1024) return `${Math.round(v)} B/s`;
    if (v < 1024 * 1024) return `${(v / 1024).toFixed(1)} KB/s`;
    if (v < 1024 * 1024 * 1024) return `${(v / (1024 * 1024)).toFixed(2)} MB/s`;
    return `${(v / (1024 ** 3)).toFixed(2)} GB/s`;
  }

  function fmtBytes(b) {
    const v = Number(b) || 0;
    if (v < 1024) return `${Math.round(v)} B`;
    if (v < 1024 * 1024) return `${(v / 1024).toFixed(1)} KB`;
    if (v < 1024 * 1024 * 1024) return `${(v / (1024 * 1024)).toFixed(1)} MB`;
    return `${(v / (1024 ** 3)).toFixed(2)} GB`;
  }

  function fmtFlowKb(kb) {
    const v = Number(kb) || 0;
    if (v <= 0) return '0 MB';
    return fmtBytes(v * 1024);
  }

  function fmtTime(unix) {
    if (!unix) return '';
    const d = new Date(unix * 1000);
    const pad = (n) => String(n).padStart(2, '0');
    return `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
  }

  function fmtDuration(sec) {
    const s = Math.max(0, Math.floor(Number(sec) || 0));
    const h = Math.floor(s / 3600);
    const m = Math.floor((s % 3600) / 60);
    if (h > 0) return `${h} 小时 ${m} 分钟`;
    return `${m} 分钟`;
  }

  let toastTimer = null;
  function toast(msg, ms = 2200) {
    const el = $('toast');
    if (!el) return;
    el.textContent = msg;
    el.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { el.hidden = true; }, ms);
  }

  function syncThemeSeg() {
    const t = document.documentElement.dataset.theme || 'light';
    const seg = $('themeSeg');
    if (seg) {
      seg.querySelectorAll('button').forEach((b) => {
        const on = b.dataset.themeOpt === t;
        b.classList.toggle('on', on);
        b.setAttribute('aria-checked', String(on));
      });
    }
  }

  function applyTheme(theme) {
    const t = ['light', 'dark', 'system'].includes(theme) ? theme : 'light';
    document.documentElement.dataset.theme = t;
    try { localStorage.setItem('cn_theme', t); } catch (_) {}
    postHost(`theme:${t}`);
    syncThemeSeg();
  }

  function syncAccentDots() {
    const a = document.documentElement.dataset.accent || 'mono';
    const wrap = $('accentDots');
    if (wrap) {
      wrap.querySelectorAll('button').forEach((b) => {
        const on = b.dataset.accentOpt === a;
        b.classList.toggle('on', on);
        b.setAttribute('aria-checked', String(on));
      });
    }
  }

  function applyAccent(accent) {
    const a = ['mono', 'teal', 'blue', 'green', 'amber', 'indigo'].includes(accent) ? accent : 'mono';
    document.documentElement.dataset.accent = a;
    try { localStorage.setItem('cn_accent', a); } catch (_) {}
    syncAccentDots();
  }

  function syncScaleSeg() {
    const s = String(document.documentElement.dataset.scale || '100');
    const seg = $('scaleSeg');
    if (seg) {
      seg.querySelectorAll('button').forEach((b) => {
        const on = b.dataset.scaleOpt === s;
        b.classList.toggle('on', on);
        b.setAttribute('aria-checked', String(on));
      });
    }
  }

  function applyScale(scale) {
    const s = ['95', '100', '110', '120'].includes(String(scale)) ? String(scale) : '100';
    document.documentElement.dataset.scale = s;
    try { localStorage.setItem('cn_scale', s); } catch (_) {}
    syncScaleSeg();
  }

  function syncBoolSeg(id) {
    const inp = $(id);
    if (!inp) return;
    const seg = document.querySelector(`.bool-seg[data-for="${id}"]`);
    if (!seg) return;
    const on = !!inp.checked;
    seg.querySelectorAll('button').forEach((b) => {
      const active = (b.dataset.val === '1') === on;
      b.classList.toggle('on', active);
      b.setAttribute('aria-checked', String(active));
    });
  }

  function syncAllBoolSegs() {
    document.querySelectorAll('.bool-seg[data-for]').forEach((seg) => syncBoolSeg(seg.dataset.for));
  }

  function initBoolSegs() {
    document.querySelectorAll('.bool-seg[data-for]').forEach((seg) => {
      const id = seg.dataset.for;
      seg.querySelectorAll('button').forEach((b) => {
        b.addEventListener('click', () => {
          const inp = $(id);
          if (!inp || inp.disabled) return;
          const want = b.dataset.val === '1';
          if (inp.checked === want) return;
          inp.checked = want;
          syncBoolSeg(id);
          inp.dispatchEvent(new Event('change', { bubbles: true }));
        });
      });
    });
    syncAllBoolSegs();
  }

  const state = {
    version: '3.0.0',
    mode: 'user',
    isWindows: true,
    status: null,
    session: null,
    config: null,
    accounts: [],
    accountsWarning: null,
    carrierOptions: [['校园网', ''], ['中国联通', '@unicom'], ['中国移动', '@cmcc'], ['中国电信', '@telecom']],
    presets: [],
    presetsLoaded: false,
    autostart: false,
    service: { supported: false, installed: false, running: false, state_text: '未安装' },
    selfService: null,
    ssLoading: false,
    legacyDirs: [],
    traffic: null,
    logs: [],
    logFilter: 'ALL',
    logQuery: '',
    activeTab: 'status',
    settingsSub: 'general',
    panelAccOpen: false,
    statusAccOpen: false,
    sparkOpen: false,
    editingIdx: -1,
    addingNew: false,
    lastDiscovery: null,
    updateUrl: '',
    cfgDirty: false,
    dragIdx: -1,
  };

  let readySent = false;
  let lastPanelH = 0;
  function notifyPanelResize() {
    if (!IS_PANEL) return;
    const wrap = $('panelWrap');
    if (!wrap) return;
    const h = Math.ceil(wrap.getBoundingClientRect().height);
    if (h > 40 && Math.abs(h - lastPanelH) >= 1) {
      lastPanelH = h;
      postHost(`resize:${h}`);
    }
  }

  function signalReady() {
    if (readySent) return;
    readySent = true;
    notifyPanelResize();
    requestAnimationFrame(() => {
      notifyPanelResize();
      postHost('ready');
    });
  }

  // ==================== ON-DEMAND TRAFFIC POLLING (0 when hidden/closed) ====================
  let trafficTimer = null;
  let trafficInFlight = false;

  async function fetchTraffic() {
    if (trafficInFlight) return;
    trafficInFlight = true;
    try {
      state.traffic = await api('/api/traffic');
      if (IS_PANEL) renderPanelTraffic();
      else renderStatusTraffic();
    } catch (_) {
    } finally {
      trafficInFlight = false;
    }
  }

  function syncTrafficTimer() {
    const shouldPoll = !document.hidden && (IS_PANEL || state.activeTab === 'status');
    if (shouldPoll && !trafficTimer) {
      fetchTraffic();
      trafficTimer = setInterval(fetchTraffic, 1000);
    } else if (!shouldPoll && trafficTimer) {
      clearInterval(trafficTimer);
      trafficTimer = null;
    }
  }

  // ==================== SSE REAL-TIME STREAM ====================
  let es = null;
  function connectSse() {
    if (es) { try { es.close(); } catch (_) {} }
    const url = `/api/events?token=${encodeURIComponent(TOKEN)}`;
    es = new EventSource(url);
    es.addEventListener('status', (e) => {
      try {
        state.status = JSON.parse(e.data);
        renderAllStatus();
      } catch (_) {}
    });
    es.addEventListener('session', (e) => {
      try {
        state.session = JSON.parse(e.data);
        renderAllStatus();
      } catch (_) {}
    });
    es.addEventListener('accounts', (e) => {
      try {
        const d = JSON.parse(e.data);
        state.accounts = d.accounts || [];
        state.accountsWarning = d.warning || null;
        if (d.carrier_options) state.carrierOptions = d.carrier_options;
        renderSwitchLists();
        if (!IS_PANEL) renderAccountsTab();
      } catch (_) {}
    });
    es.addEventListener('config', (e) => {
      try {
        state.config = JSON.parse(e.data);
        applyTheme(state.config.ui_theme || 'light');
        if (state.config.ui_accent) applyAccent(state.config.ui_accent);
        if (state.config.ui_font_scale) applyScale(state.config.ui_font_scale);
        if (!state.cfgDirty && !IS_PANEL) fillConfigForm();
        renderAllStatus();
        if (!IS_PANEL) renderSelfService();
      } catch (_) {}
    });
    es.addEventListener('selfservice', (e) => {
      try {
        state.selfService = JSON.parse(e.data);
        if (IS_PANEL) renderPanelBalance();
        else renderSelfService();
      } catch (_) {}
    });
    es.addEventListener('log', (e) => {
      if (IS_PANEL) return;
      try {
        const line = JSON.parse(e.data);
        state.logs.push(line);
        if (state.logs.length > 1000) state.logs.splice(0, state.logs.length - 1000);
        if (state.activeTab === 'logs') appendOrRenderLog(line);
      } catch (_) {}
    });
    es.addEventListener('shutdown', () => {
      postHost('close');
    });
  }

  // ==================== SHARED HELPERS ====================
  function activeAccountMatch(a) {
    const st = state.status;
    if (!st || !st.account_full) return false;
    return a.full.toLowerCase() === st.account_full.toLowerCase();
  }

  function renderSwitchListInto(el, onPick) {
    if (!el) return;
    if (!state.accounts.length) {
      el.innerHTML = '<div class="sw-empty">暂无账号，请先在主窗口添加</div>';
      return;
    }
    el.innerHTML = state.accounts.map((a) => {
      const cur = activeAccountMatch(a);
      const role = a.is_primary ? '主' : `备${a.index}`;
      return `<button type="button" class="sw-item" data-idx="${a.index}" data-full="${esc(a.full)}">
        <span class="sw-chk">${cur ? '✓' : ''}</span>
        <span class="sw-who">
          <span class="sw-name">${esc(a.name)}</span>
          <span class="sw-id mono">${esc(a.full)} · ${esc(a.carrier)}</span>
        </span>
        <span class="tag">${esc(role)}</span>
      </button>`;
    }).join('');
    el.querySelectorAll('.sw-item').forEach((btn) => {
      btn.addEventListener('click', () => {
        onPick(Number(btn.dataset.idx), btn.dataset.full || '');
      });
    });
  }

  function renderSwitchLists() {
    if (IS_PANEL) {
      renderSwitchListInto($('pAccList'), async (idx, full) => {
        togglePanelAcc(false);
        try {
          await api('/api/switch', { method: 'POST', body: { index: idx, expected_full: full } });
        } catch (e) { toast(e.message); }
      });
      notifyPanelResize();
    } else {
      renderSwitchListInto($('sAccList'), async (idx, full) => {
        toggleStatusAcc(false);
        try {
          await api('/api/switch', { method: 'POST', body: { index: idx, expected_full: full } });
          toast('已发起切换账号');
        } catch (e) { toast(e.message); }
      });
    }
  }

  function shortStateWord(st) {
    if (!st) return '启动中…';
    if (st.state === 'failed') return '登录失败';
    return st.state_text || '未知';
  }

  // ==================== MINI TRAY PANEL RENDER ====================
  function renderPanel() {
    const st = state.status;
    if (!st) return;
    $('pDot').dataset.state = st.state;
    $('pStateText').textContent = shortStateWord(st);
    const subParts = [];
    if (st.state === 'failed' && st.cooldown_sec > 0) subParts.push(`${st.cooldown_sec}s 后重试`);
    else if (st.state === 'online' && state.session?.session_duration_sec > 0) subParts.push(`已在线 ${fmtDuration(state.session.session_duration_sec)}`);
    else if (st.state === 'paused') subParts.push('已暂停自动守护');
    $('pStateSub').textContent = subParts.join(' · ');

    const btn = $('pActionBtn');
    if (st.state === 'online') {
      btn.textContent = '下线';
      btn.className = 'btn ghost sm';
    } else if (st.state === 'reconnecting') {
      btn.textContent = '连接中…';
      btn.className = 'btn ghost sm';
    } else {
      btn.textContent = '登录';
      btn.className = 'btn primary sm';
    }

    $('pAccVal').textContent = st.account ? `${st.account}` : (st.account_full || '未登录');
    $('pAccVal').className = `v ${st.account || st.account_full ? '' : 'muted'}`;

    renderPanelTraffic();
    renderPanelBalance();

    const pKey = $('pPortalKey');
    const pVal = $('pPortalVal');
    if (st.state === 'failed' && st.last_attempts?.length) {
      pKey.textContent = '原因';
      const first = st.last_attempts[0];
      pVal.textContent = `${first.name ? first.name + '：' : ''}${first.reason}`;
      pVal.className = 'v err';
    } else if (st.state === 'nocampus' && !st.portal) {
      pKey.textContent = '门户';
      pVal.textContent = '未配置';
      pVal.className = 'v warn';
    } else {
      pKey.textContent = '门户';
      pVal.textContent = st.portal || '未配置';
      pVal.className = 'v mono';
    }
    pVal.title = pVal.textContent;

    $('pModeTag').textContent = state.mode === 'service' ? '服务' : '';
    renderSwitchLists();
    notifyPanelResize();
  }

  function renderPanelTraffic() {
    const ip = state.status?.ip || '';
    const t = state.traffic;
    const rate = t ? `↓ ${fmtRate(t.down_bps)} · ↑ ${fmtRate(t.up_bps)}` : '';
    const wrap = $('pNetVal');
    const ipEl = wrap?.querySelector('.net-ip');
    const rateEl = $('pNetRate');
    if (ipEl && rateEl) {
      ipEl.textContent = ip || (rate ? '本机网卡' : '—');
      rateEl.textContent = rate;
      wrap.title = [ip, rate].filter(Boolean).join(' · ');
    }
    notifyPanelResize();
  }

  function renderPanelBalance() {
    const row = $('pBalRow');
    const configured = !!(state.config && state.config.self_service_url);
    row.hidden = !configured;
    if (!configured) return;
    const ss = state.selfService;
    const val = $('pBalVal');
    if (ss && ss.ok && ss.info) {
      val.textContent = `¥${Number(ss.info.left_money || 0).toFixed(2)}`;
      val.className = `v mono ${ss.info.is_stopped ? 'err' : ''}`;
    } else if (ss && ss.needs_captcha) {
      val.textContent = '需主窗口验证';
      val.className = 'v warn';
    } else if (ss && ss.error_message) {
      val.textContent = '刷新失败';
      val.className = 'v err';
    } else {
      val.textContent = '点击刷新';
      val.className = 'v muted';
    }
    notifyPanelResize();
  }

  function togglePanelAcc(force) {
    state.panelAccOpen = typeof force === 'boolean' ? force : !state.panelAccOpen;
    $('pAccRow').setAttribute('aria-expanded', String(state.panelAccOpen));
    $('pAccFold').classList.toggle('open', state.panelAccOpen);
    setTimeout(notifyPanelResize, 20);
    setTimeout(notifyPanelResize, 260);
  }

  // ==================== MAIN WINDOW: STATUS TAB ====================
  function renderStatusTab() {
    const st = state.status;
    if (!st) return;
    $('sDot').dataset.state = st.state;
    $('sStateText').textContent = st.state_text || '启动中';
    const sideDot = $('sideDot');
    const sideTxt = $('sideStatusText');
    if (sideDot) sideDot.dataset.state = st.state;
    if (sideTxt) {
      sideTxt.textContent = st.state === 'online' && st.ip
        ? `${st.state_text} · ${st.ip}`
        : (st.state_text || '启动中…');
    }

    const subs = [];
    if (st.state === 'failed' && st.cooldown_sec > 0) subs.push(`${st.cooldown_sec} 秒后自动重试`);
    else if (st.state === 'online') subs.push(`自动守护中 · 兜底 ${st.interval}s`);
    else if (st.state === 'paused') subs.push('点击「登录」恢复自动守护');
    else if (st.state === 'nocampus') subs.push(st.portal ? '门户暂不可达，已静默等待' : '请先在设置中配置门户地址');
    if (st.last_check_unix) subs.push(`上次检测 ${fmtTime(st.last_check_unix)}`);
    $('sStateSub').textContent = subs.join(' · ');

    const act = $('sActionBtn');
    const rechk = $('sRecheckBtn');
    if (st.state === 'online') {
      act.textContent = '下线';
      act.className = 'btn ghost';
      rechk.hidden = false;
    } else if (st.state === 'reconnecting') {
      act.textContent = '连接中…';
      act.className = 'btn ghost';
      rechk.hidden = true;
    } else {
      act.textContent = '登录';
      act.className = 'btn primary';
      rechk.hidden = true;
    }

    const att = $('sAttempts');
    if (st.last_attempts && st.last_attempts.length) {
      att.hidden = false;
      att.innerHTML = st.last_attempts.map((a) =>
        `<div class="att-line"><b>${esc(a.name || a.full || '尝试')}</b><span>${esc(a.reason)}</span></div>`
      ).join('');
    } else {
      att.hidden = true;
      att.innerHTML = '';
    }

    $('sAccVal').textContent = st.account_text || '未登录';
    $('sAccSub').textContent = state.accounts.length ? `已保存 ${state.accounts.length} 个账号，点击快速切换` : '尚未添加账号';

    const isOnline = st.state === 'online';
    $('sIpVal').textContent = st.ip || '—';
    $('sIpSub').textContent = (isOnline && state.session?.ipv6) ? `IPv6 ${state.session.ipv6}` : '';

    $('sPortalVal').textContent = st.portal || '未配置';
    const ptag = $('sProtoTag');
    if (st.portal && st.protocol) {
      ptag.textContent = st.protocol;
      ptag.hidden = false;
    } else {
      ptag.hidden = true;
    }
    const pSub = [];
    if (isOnline && state.session?.online) {
      if (state.session.used_flow_kb > 0) pSub.push(`门户已用 ${fmtFlowKb(state.session.used_flow_kb)}`);
      if (state.session.session_duration_sec > 0) pSub.push(`时长 ${fmtDuration(state.session.session_duration_sec)}`);
    }
    $('sPortalSub').textContent = pSub.join(' · ');

    renderStatusTraffic();
  }

  function renderStatusTraffic() {
    const t = state.traffic;
    if (!t) return;
    $('sTrafficVal').textContent = `↓ ${fmtRate(t.down_bps)} · ↑ ${fmtRate(t.up_bps)}`;
    $('sTrafficSub').textContent = `本次 ↓ ${fmtBytes(t.session_down_bytes)} · ↑ ${fmtBytes(t.session_up_bytes)}`;
    $('sSparkAdapter').textContent = t.adapter_name || '本机网卡';

    if (!state.sparkOpen) return;
    const hist = Array.isArray(t.history) ? t.history.slice(-48) : [];
    const W = 480, H = 76, PAD_TOP = 6, PAD_BOT = 2;
    const n = 48;
    const offset = n - hist.length;

    let peak = 1024;
    for (const p of hist) {
      peak = Math.max(peak, Number(p.down_bps) || 0, Number(p.up_bps) || 0);
    }
    $('sSparkPeak').textContent = `峰值 ${fmtRate(peak)}`;

    const toY = (v) => H - PAD_BOT - ((Number(v) || 0) / peak) * (H - PAD_TOP - PAD_BOT);
    const toX = (i) => (i / (n - 1)) * W;
    let dDown = '', dUp = '', dArea = '';
    if (hist.length >= 1) {
      const startX = toX(offset).toFixed(1);
      hist.forEach((p, idx) => {
        const i = offset + idx;
        const x = toX(i).toFixed(1);
        const yd = toY(p.down_bps).toFixed(1);
        const yu = toY(p.up_bps).toFixed(1);
        dDown += (idx === 0 ? 'M' : 'L') + `${x},${yd}`;
        dUp += (idx === 0 ? 'M' : 'L') + `${x},${yu}`;
      });
      if (hist.length === 1) {
        const y0 = toY(hist[0].down_bps).toFixed(1);
        dDown = `M${toX(offset - 1 >= 0 ? offset - 1 : 0).toFixed(1)},${y0}L${startX},${y0}`;
      }
      dArea = `${dDown}L${W},${H - 1}L${startX},${H - 1}Z`;
    }
    $('sSparkDown').setAttribute('d', dDown);
    $('sSparkUp').setAttribute('d', dUp);
    $('sSparkArea').setAttribute('d', dArea);
  }

  function toggleStatusAcc(force) {
    state.statusAccOpen = typeof force === 'boolean' ? force : !state.statusAccOpen;
    $('sAccRow').setAttribute('aria-expanded', String(state.statusAccOpen));
    $('sAccFold').classList.toggle('open', state.statusAccOpen);
  }

  function renderSelfService() {
    const configured = !!(state.config && state.config.self_service_url);
    $('ssRefreshBtn').hidden = !configured;
    const emptyRow = $('ssEmptyRow');
    const capBox = $('ssCaptchaBox');
    const infoWrap = $('ssInfoWrap');
    const devSec = $('ssDevicesSection');

    if (!configured) {
      emptyRow.hidden = false;
      $('ssEmptyTitle').textContent = '未配置自助服务地址';
      $('ssEmptySub').textContent = '在「设置 / 网络与门户」中填写或使用「自动探测门户」即可查看余额、套餐与在线设备';
      $('ssGoSettingsBtn').hidden = false;
      capBox.hidden = true;
      infoWrap.hidden = true;
      if (devSec) devSec.hidden = true;
      return;
    }

    const ss = state.selfService;
    if (!ss) {
      emptyRow.hidden = false;
      $('ssEmptyTitle').textContent = state.ssLoading ? '正在查询账户信息…' : '按需查询账户信息';
      $('ssEmptySub').textContent = state.ssLoading ? '正在向校园网自助服务拉取余额、套餐与在线设备' : '点击右上角「刷新余额与设备」，后台不做静默轮询';
      $('ssGoSettingsBtn').hidden = true;
      capBox.hidden = true;
      infoWrap.hidden = true;
      if (devSec) devSec.hidden = true;
      return;
    }

    if (ss.needs_captcha) {
      emptyRow.hidden = true;
      capBox.hidden = false;
      infoWrap.hidden = true;
      if (devSec) devSec.hidden = true;
      const img = $('ssCaptchaImg');
      const fb = $('ssCaptchaFallback');
      if (ss.captcha_data_url) {
        img.hidden = false;
        fb.hidden = true;
        img.src = ss.captcha_data_url;
      } else {
        img.hidden = true;
        img.removeAttribute('src');
        fb.hidden = false;
      }
      $('ssCaptchaMsg').textContent = ss.error_message || '请输入验证码';
      $('ssCaptchaInput').value = '';
      setTimeout(() => $('ssCaptchaInput').focus(), 40);
      return;
    }

    if (!ss.ok || !ss.info) {
      emptyRow.hidden = false;
      $('ssEmptyTitle').textContent = '自助服务查询未成功';
      $('ssEmptySub').textContent = ss.error_message || '请稍后重试';
      $('ssGoSettingsBtn').hidden = true;
      capBox.hidden = true;
      infoWrap.hidden = true;
      if (devSec) devSec.hidden = true;
      return;
    }

    emptyRow.hidden = true;
    capBox.hidden = true;
    infoWrap.hidden = false;
    if (devSec) devSec.hidden = false;
    const info = ss.info;
    $('ssBalanceVal').textContent = `¥${Number(info.left_money || 0).toFixed(2)}`;
    const pkgParts = [info.package_name, info.status_text, info.stop_reason].filter(Boolean);
    $('ssPkgSub').textContent = pkgParts.join(' · ') || '—';
    $('ssStopTag').hidden = !info.is_stopped;

    const hasFlow = (info.use_flow_kb > 0) || (info.left_flow_kb > 0);
    $('ssFlowRow').hidden = !hasFlow;
    if (hasFlow) {
      $('ssFlowVal').textContent = info.left_flow_kb > 0 ? `剩余 ${fmtFlowKb(info.left_flow_kb)}` : `已用 ${fmtFlowKb(info.use_flow_kb)}`;
      $('ssFlowSub').textContent = info.left_flow_kb > 0 && info.use_flow_kb > 0 ? `已用 ${fmtFlowKb(info.use_flow_kb)}` : '';
    }

    const devs = info.online_devices || [];
    $('ssDevicesCount').textContent = info.max_devices > 0 ? `${devs.length} / ${info.max_devices}` : String(devs.length);
    $('ssDevicesSub').textContent = info.fetched_at_unix ? `更新于 ${fmtTime(info.fetched_at_unix)}` : '';
    const dl = $('ssDevicesList');
    if (!devs.length) {
      dl.innerHTML = `<div class="row"><div class="who"><div class="name muted-name">暂无在线设备记录</div></div></div>`;
    } else {
      dl.innerHTML = devs.map((d) => {
        const title = d.host_name || d.terminal_type || d.ip || '未知设备';
        const sub = [d.ip, d.mac, d.login_time].filter(Boolean).join(' · ');
        return `<div class="row">
          <div class="who">
            <div class="name">${esc(title)}</div>
            <div class="sub mono">${esc(sub)}</div>
          </div>
          <button type="button" class="btn ghost sm" data-kick="${esc(d.session_id)}">下线</button>
        </div>`;
      }).join('');
    }
    dl.querySelectorAll('[data-kick]').forEach((btn) => {
      btn.addEventListener('click', async () => {
        btn.disabled = true;
        try {
          const r = await api('/api/selfservice/kick', {
            method: 'POST',
            body: { session_id: btn.dataset.kick, expected_uid: info.user_name || '' },
          });
          toast(r.message || (r.ok ? '已下线该设备' : '下线失败'));
          if (r.ok) refreshSelfService();
        } catch (e) { toast(e.message); }
        finally { btn.disabled = false; }
      });
    });
  }

  async function refreshSelfService(captcha) {
    if (state.ssLoading) return;
    state.ssLoading = true;
    const btn = $('ssRefreshBtn');
    const pIcon = $('pBalRow')?.querySelector('.spin-target');
    if (btn) { btn.disabled = true; btn.textContent = '查询中…'; }
    if (pIcon) pIcon.classList.add('spin');
    if (!IS_PANEL && !state.selfService) renderSelfService();
    try {
      const res = await api('/api/selfservice', {
        method: 'POST',
        body: captcha ? { captcha } : {},
      });
      state.selfService = res;
      if (IS_PANEL) renderPanelBalance();
      else renderSelfService();
    } catch (e) {
      toast(e.message);
    } finally {
      state.ssLoading = false;
      if (btn) { btn.disabled = false; btn.textContent = '刷新余额与设备'; }
      if (pIcon) pIcon.classList.remove('spin');
      if (!IS_PANEL && !state.selfService) renderSelfService();
    }
  }

  // Local 1-second cooldown countdown while visible (zero IPC polling).
  let cdTimer = null;
  function syncCooldownTimer() {
    const need = !document.hidden && state.status && state.status.state === 'failed' && state.status.cooldown_sec > 0;
    if (need && !cdTimer) {
      cdTimer = setInterval(() => {
        if (!state.status || state.status.state !== 'failed' || state.status.cooldown_sec <= 0) {
          syncCooldownTimer();
          return;
        }
        state.status.cooldown_sec = Math.max(0, state.status.cooldown_sec - 1);
        const sub = $(IS_PANEL ? 'pStateSub' : 'sStateSub');
        if (sub && state.status.cooldown_sec > 0) {
          sub.textContent = IS_PANEL
            ? sub.textContent.replace(/\d+s 后重试/, `${state.status.cooldown_sec}s 后重试`)
            : sub.textContent.replace(/\d+ 秒后自动重试/, `${state.status.cooldown_sec} 秒后自动重试`);
        } else {
          renderAllStatus();
        }
      }, 1000);
    } else if (!need && cdTimer) {
      clearInterval(cdTimer);
      cdTimer = null;
    }
  }

  function renderAllStatus() {
    if (IS_PANEL) renderPanel();
    else renderStatusTab();
    syncCooldownTimer();
  }

  // ==================== MAIN WINDOW: ACCOUNTS TAB ====================
  function buildAccountEditor(initial, isNew) {
    const carrierOpts = state.carrierOptions.map(([k, v]) =>
      `<option value="${esc(k)}" ${k === (initial.carrier || '校园网') ? 'selected' : ''}>${esc(k)}${v ? ` (${esc(v)})` : ''}</option>`
    ).join('');
    return `<div class="editor-body">
      <div class="ed-grid">
        <div class="ed-field">
          <label>备注名称</label>
          <input type="text" class="inp full" data-f="name" value="${esc(initial.name || '')}" placeholder="例如 主账号">
        </div>
        <div class="ed-field">
          <label>学号 / 账号</label>
          <input type="text" class="inp full mono" data-f="id" value="${esc(initial.id || '')}" placeholder="支持直接带 @后缀">
        </div>
        <div class="ed-field">
          <label>运营商</label>
          <select class="inp full" data-f="carrier">${carrierOpts}</select>
        </div>
        <div class="ed-field">
          <label>密码${isNew ? '' : '（留空保持不变）'}</label>
          <div class="ed-pwd">
            <input type="password" class="inp" data-f="password" value="" placeholder="${isNew ? '输入密码' : '留空保留原密文'}" autocomplete="new-password">
            <button type="button" class="btn ghost sm" data-toggle-pwd>显示</button>
          </div>
        </div>
      </div>
      <div class="ed-foot">
        <button type="button" class="btn ghost sm" data-ed-cancel>取消</button>
        <button type="button" class="btn primary sm" data-ed-save>保存</button>
      </div>
    </div>`;
  }

  function renderAccountsTab() {
    const warn = $('accWarnBanner');
    if (state.accountsWarning) {
      warn.textContent = state.accountsWarning;
      warn.hidden = false;
    } else {
      warn.hidden = true;
    }

    const list = $('accList');
    if (!state.accounts.length) {
      list.innerHTML = `<div class="empty-state"><b>暂无账号</b>点击右上角「新增账号」添加主账号或备选账号</div>`;
    } else {
      list.innerHTML = state.accounts.map((a, i) => {
        const badge = a.is_primary ? '主' : String(i + 1);
        const pwdTag = a.undecryptable ? '无法解密' : (a.has_password ? (a.encrypted ? '已加密' : '已设置') : '未设置密码');
        const cur = activeAccountMatch(a);
        const curOnline = cur && state.status?.state === 'online';
        const editing = state.editingIdx === i;
        return `<div class="row acc-row" draggable="true" data-idx="${i}">
          <span class="grip" aria-hidden="true"></span>
          <span class="acc-badge ${a.is_primary ? 'primary' : ''}">${esc(badge)}</span>
          <div class="who">
            <div class="name">${esc(a.name)}${cur ? ' · 当前' : ''}</div>
            <div class="sub mono">${esc(a.full)} · ${esc(a.carrier)} · ${esc(pwdTag)}</div>
          </div>
          <div class="row-acts">
            <button type="button" class="text ${curOnline ? 'ghost-slot' : ''}" data-acc-use="${i}">使用</button>
            <button type="button" class="text ${i === 0 ? 'ghost-slot' : ''}" data-acc-up="${i}" title="上移">↑</button>
            <button type="button" class="text ${i === state.accounts.length - 1 ? 'ghost-slot' : ''}" data-acc-dn="${i}" title="下移">↓</button>
            <button type="button" class="text" data-acc-edit="${i}">${editing ? '收起' : '编辑'}</button>
            <button type="button" class="text danger" data-acc-del="${i}">删除</button>
          </div>
        </div>
        ${editing ? `<div class="inline-ed" data-ed-idx="${i}">${buildAccountEditor(a, false)}</div>` : ''}`;
      }).join('');
    }

    // Bind row actions & drag-and-drop
    list.querySelectorAll('[data-acc-use]').forEach((b) => b.addEventListener('click', async () => {
      const idx = Number(b.dataset.accUse);
      const a = state.accounts[idx];
      try {
        await api('/api/switch', { method: 'POST', body: { index: idx, expected_full: a?.full } });
        toast(`已切换至 ${a?.name || idx}`);
      } catch (e) { toast(e.message); }
    }));
    list.querySelectorAll('[data-acc-up]').forEach((b) => b.addEventListener('click', () => moveAccount(Number(b.dataset.accUp), -1)));
    list.querySelectorAll('[data-acc-dn]').forEach((b) => b.addEventListener('click', () => moveAccount(Number(b.dataset.accDn), 1)));
    list.querySelectorAll('[data-acc-edit]').forEach((b) => b.addEventListener('click', () => {
      const i = Number(b.dataset.accEdit);
      state.editingIdx = state.editingIdx === i ? -1 : i;
      state.addingNew = false;
      $('accNewFold').classList.remove('open');
      renderAccountsTab();
    }));
    list.querySelectorAll('[data-acc-del]').forEach((b) => b.addEventListener('click', () => deleteAccount(Number(b.dataset.accDel))));

    list.querySelectorAll('.acc-row').forEach((row) => {
      row.addEventListener('dragstart', (e) => {
        state.dragIdx = Number(row.dataset.idx);
        row.classList.add('dragging');
        e.dataTransfer.effectAllowed = 'move';
      });
      row.addEventListener('dragend', () => {
        row.classList.remove('dragging');
        list.querySelectorAll('.drag-over').forEach((r) => r.classList.remove('drag-over'));
        state.dragIdx = -1;
      });
      row.addEventListener('dragover', (e) => {
        e.preventDefault();
        row.classList.add('drag-over');
      });
      row.addEventListener('dragleave', () => row.classList.remove('drag-over'));
      row.addEventListener('drop', (e) => {
        e.preventDefault();
        row.classList.remove('drag-over');
        const to = Number(row.dataset.idx);
        if (state.dragIdx >= 0 && state.dragIdx !== to) reorderAccount(state.dragIdx, to);
      });
    });

    const edWrap = list.querySelector('.inline-ed');
    if (edWrap) wireEditor(edWrap, Number(edWrap.dataset.edIdx));
  }

  function wireEditor(container, editIdx) {
    const pwdBtn = container.querySelector('[data-toggle-pwd]');
    const pwdInp = container.querySelector('[data-f="password"]');
    if (pwdBtn && pwdInp) {
      pwdBtn.addEventListener('click', () => {
        const show = pwdInp.type === 'password';
        pwdInp.type = show ? 'text' : 'password';
        pwdBtn.textContent = show ? '隐藏' : '显示';
      });
    }
    container.querySelector('[data-ed-cancel]').addEventListener('click', () => {
      state.editingIdx = -1;
      state.addingNew = false;
      $('accNewFold').classList.remove('open');
      renderAccountsTab();
    });
    container.querySelector('[data-ed-save]').addEventListener('click', async () => {
      const name = container.querySelector('[data-f="name"]').value.trim();
      const id = container.querySelector('[data-f="id"]').value.trim();
      const carrier = container.querySelector('[data-f="carrier"]').value;
      const password = pwdInp.value;
      if (!id) { toast('学号不能为空'); return; }
      const inputs = toAccountInputs(state.accounts);
      if (editIdx >= 0) {
        const prev = state.accounts[editIdx];
        inputs[editIdx] = { name, id, carrier, password, keep_password: !password, prev_id: prev.id };
      } else {
        inputs.push({ name, id, carrier, password, keep_password: false, prev_id: '' });
      }
      const ok = await submitAccounts(inputs);
      if (ok) {
        state.editingIdx = -1;
        state.addingNew = false;
        $('accNewFold').classList.remove('open');
      }
    });
  }

  function toAccountInputs(views) {
    return views.map((a) => ({
      name: a.name, id: a.id, carrier: a.carrier, password: '', keep_password: true, prev_id: a.id,
    }));
  }

  async function submitAccounts(inputs) {
    try {
      const res = await api('/api/accounts', { method: 'POST', body: { accounts: inputs } });
      state.accounts = res.accounts || [];
      state.accountsWarning = res.warning || null;
      renderAccountsTab();
      renderSwitchLists();
      renderAllStatus();
      toast('已保存账号');
      return true;
    } catch (e) {
      toast(e.message);
      return false;
    }
  }

  function moveAccount(idx, delta) {
    const to = idx + delta;
    if (to < 0 || to >= state.accounts.length) return;
    reorderAccount(idx, to);
  }

  function reorderAccount(from, to) {
    const inputs = toAccountInputs(state.accounts);
    const [item] = inputs.splice(from, 1);
    inputs.splice(to, 0, item);
    state.editingIdx = -1;
    submitAccounts(inputs);
  }

  function deleteAccount(idx) {
    const inputs = toAccountInputs(state.accounts).filter((_, i) => i !== idx);
    state.editingIdx = -1;
    submitAccounts(inputs);
  }

  // ==================== MAIN WINDOW: SETTINGS TAB ====================
  function fillConfigForm() {
    const c = state.config;
    if (!c) return;
    $('cfgHost').value = c.portal_host || '';
    $('cfgScheme').value = c.portal_scheme || 'http';
    $('cfgPort').value = c.portal_port || 801;
    $('cfgProtocol').value = c.protocol || 'eportal';
    $('cfgHttpMethod').value = c.http_method || 'get';
    $('cfgPrefix').value = c.account_prefix ?? 'auto';
    $('cfgInsecureTls').checked = !!c.insecure_tls;
    $('cfgSelfUrl').value = c.self_service_url || '';
    $('cfgLoginMethod').value = c.login_method ?? 1;
    $('cfgTerminalType').value = String(c.terminal_type || 1);
    $('cfgJsVersion').value = c.js_version || '4.1.3';
    $('cfgSendIpm').checked = !!c.send_ipm;
    $('cfgAcIp').value = c.wlan_ac_ip || '';
    $('cfgAcName').value = c.wlan_ac_name || '';
    $('cfgUserIp').value = c.wlan_user_ip || '';
    $('cfgUserMac').value = c.wlan_user_mac || '';
    $('cfgInterval').value = c.interval_seconds || 60;
    $('cfgRetry').value = c.login_retry_count || 3;
    $('cfgWait').value = c.post_login_wait_sec || 45;
    $('cfgNotify').checked = !!c.notify_enabled;
    syncAllBoolSegs();
    syncThemeSeg();
    syncAccentDots();
    syncScaleSeg();
    if (c.preset_id) {
      $('presetCurSub').textContent = `当前预设：${c.preset_id}（可随时搜索切换）`;
    } else {
      $('presetCurSub').textContent = '覆盖 33 所 Dr.COM / 华为高校';
    }
    setCfgDirty(false);
  }

  function setCfgDirty(dirty) {
    state.cfgDirty = dirty;
    const btn = $('cfgSaveBtn');
    if (btn) {
      btn.textContent = dirty ? '保存设置 *' : '保存设置';
      btn.className = `btn ${dirty ? 'primary' : 'ghost'} sm`;
    }
    const bar = $('cfgDirtyBar');
    if (bar) {
      bar.hidden = !(dirty && state.activeTab === 'settings' && state.settingsSub === 'network');
    }
  }

  function renderSystemSettings() {
    $('autostartRow').hidden = !state.isWindows;
    $('serviceRow').hidden = !state.isWindows;
    $('autostartToggle').checked = !!state.autostart;
    syncBoolSeg('autostartToggle');
    const svc = state.service || {};
    const tag = $('serviceTag');
    const btn = $('serviceActionBtn');
    tag.textContent = svc.state_text || '未安装';
    tag.className = `tag ${svc.running ? 'ok' : (svc.installed ? 'warn' : '')}`;
    btn.textContent = svc.installed ? '卸载服务' : '安装服务';
    $('updateSub').textContent = `当前版本 v${state.version} · 仅手动查询 GitHub Releases`;

    const lc = $('legacyChips');
    if (state.legacyDirs && state.legacyDirs.length) {
      lc.hidden = false;
      lc.innerHTML = `<div class="chips"><span class="sec-label">发现旧版目录：</span>${
        state.legacyDirs.map((d) => `<button type="button" class="chip" data-leg="${esc(d)}">${esc(d)}</button>`).join('')
      }</div>`;
      lc.querySelectorAll('[data-leg]').forEach((c) => {
        c.addEventListener('click', () => { $('migrateDir').value = c.dataset.leg; });
      });
    } else {
      lc.hidden = true;
    }
  }

  async function ensurePresetsLoaded() {
    if (state.presetsLoaded) return;
    try {
      state.presets = await api('/api/presets');
      state.presetsLoaded = true;
      $('presetCountMeta').textContent = `${state.presets.length} 条预设`;
    } catch (_) {}
  }

  function renderPresetResults(query) {
    const box = $('presetResults');
    const q = (query || '').trim().toLowerCase();
    const matches = q
      ? state.presets.filter((p) => `${p.id} ${p.name} ${p.campus || ''} ${p.protocol} ${p.portal_host}`.toLowerCase().includes(q))
      : state.presets.slice(0, 12);
    if (!matches.length) {
      box.hidden = false;
      box.innerHTML = '<div class="sw-empty">未找到匹配高校，可选择「通用 Dr.COM」或使用自动探测</div>';
      return;
    }
    box.hidden = false;
    box.innerHTML = matches.map((p) => {
      const title = p.campus ? `${p.name}（${p.campus}）` : p.name;
      const host = p.portal_host ? `${p.portal_scheme}://${p.portal_host}:${p.portal_port}` : `端口 ${p.portal_port} · 待填写/探测`;
      return `<button type="button" class="preset-item" data-pid="${esc(p.id)}">
        <div>
          <div class="pn">${esc(title)}</div>
          <div class="ps mono">${esc(p.protocol)} · ${esc(host)}</div>
        </div>
        <span class="tag">${esc(p.vendor || 'Dr.COM')}</span>
      </button>`;
    }).join('');
    box.querySelectorAll('.preset-item').forEach((b) => {
      b.addEventListener('click', async () => {
        try {
          const res = await api('/api/config', { method: 'POST', body: { apply_preset_id: b.dataset.pid } });
          state.config = res.config;
          if (res.accounts) state.accounts = res.accounts;
          if (res.carrier_options) state.carrierOptions = res.carrier_options;
          fillConfigForm();
          renderAllStatus();
          renderSwitchLists();
          box.hidden = true;
          $('presetSearch').value = '';
          const msg = res.config.portal_host ? '已应用高校预设' : '已应用预设，请补充门户地址或点击自动探测';
          toast(msg, 2800);
        } catch (e) { toast(e.message); }
      });
    });
  }

  function renderDiscoveryResult(r) {
    const box = $('discResultBox');
    box.hidden = false;
    let title = '未发现 Dr.COM / ePortal 门户';
    let badge = '';
    let action = '';
    if (r.unsupported_vendor) {
      const vname = r.unsupported_vendor === 'srun' ? '深澜 Srun' : (r.unsupported_vendor === 'ruijie' ? '锐捷 ePortal' : r.unsupported_vendor);
      title = `检测到暂不支持的认证系统：${vname}`;
      badge = '<span class="tag warn">暂未内置</span>';
      action = '<button type="button" class="btn ghost sm" id="discExportBtn">导出脱敏诊断</button>';
    } else if (r.portal_found) {
      title = `${r.portal_scheme}://${r.portal_host}:${r.portal_port}`;
      badge = `<span class="tag ok">${esc(r.protocol)}</span>`;
      action = '<button type="button" class="btn primary sm" id="discApplyBtn">应用到设置</button>';
    }
    const notes = (r.notes || []).concat(r.protocol_warnings || []);
    const titleCls = r.portal_found ? 'ip-title mono' : 'ip-title';
    box.innerHTML = `<div class="ip-head">
      <div class="inline-grp"><span class="${titleCls}">${esc(title)}</span>${badge}</div>
      ${action}
    </div>
    ${notes.length ? `<ul>${notes.map((n) => `<li>${esc(n)}</li>`).join('')}</ul>` : ''}`;
    const applyBtn = $('discApplyBtn');
    if (applyBtn) {
      applyBtn.addEventListener('click', async () => {
        try {
          if (r.matched_preset_id) {
            await api('/api/config', { method: 'POST', body: { apply_preset_id: r.matched_preset_id } });
          }
          const patch = {
            preset_id: r.matched_preset_id || undefined,
            portal_scheme: r.portal_scheme,
            portal_host: r.portal_host,
            portal_port: r.portal_port,
            insecure_tls: !!r.insecure_tls,
            protocol: r.protocol,
            http_method: r.http_method || 'get',
            account_prefix: r.account_prefix ?? 'auto',
            js_version: r.js_version || '4.1.3',
            wlan_ac_ip: r.wlan_ac_ip || undefined,
            wlan_ac_name: r.wlan_ac_name || undefined,
            self_service_url: r.self_service_found ? r.self_service_url : undefined,
          };
          const res = await api('/api/config', { method: 'POST', body: patch });
          state.config = res.config;
          fillConfigForm();
          toast('已应用探测结果');
        } catch (e) { toast(e.message); }
      });
    }
    const expBtn = $('discExportBtn');
    if (expBtn) expBtn.addEventListener('click', exportDiag);
  }

  async function exportDiag() {
    try {
      const res = await api('/api/diag/export?save=1');
      toast(`已导出脱敏诊断：${res.filename || 'diag.json'}`, 3000);
    } catch (e) { toast(e.message); }
  }

  // ==================== MAIN WINDOW: LOGS TAB ====================
  function logMatches(line) {
    if (state.logFilter === 'WARN' && !line.includes('[WARN') && !line.includes('[ERROR')) return false;
    if (state.logFilter === 'ERROR' && !line.includes('[ERROR')) return false;
    if (state.logQuery && !line.toLowerCase().includes(state.logQuery.toLowerCase())) return false;
    return true;
  }

  const LOG_RE = /^(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2})\s+\[(\w+)\s*\]\s*(.*)$/;
  function buildLogLineNode(line) {
    const span = document.createElement('span');
    span.className = 'log-line';
    const m = LOG_RE.exec(line);
    if (m) {
      const ts = document.createElement('span');
      ts.className = 'log-ts';
      ts.textContent = m[1];
      const lvl = document.createElement('span');
      const code = m[2].toUpperCase();
      lvl.className = `log-lvl ${code === 'OK' ? 'ok' : code === 'WARN' ? 'warn' : code === 'ERROR' ? 'err' : ''}`;
      lvl.textContent = `[${code}]`;
      const msg = document.createElement('span');
      msg.textContent = m[3];
      span.append(ts, lvl, msg);
    } else {
      span.textContent = line;
    }
    return span;
  }

  function renderLogsTab() {
    const pre = $('logPre');
    if (!pre) return;
    const frag = document.createDocumentFragment();
    let count = 0;
    for (const line of state.logs) {
      if (!logMatches(line)) continue;
      frag.appendChild(buildLogLineNode(line));
      count++;
    }
    pre.textContent = '';
    if (count === 0) {
      const em = document.createElement('div');
      em.className = 'log-empty';
      em.textContent = state.logs.length ? '当前筛选条件下没有日志' : '暂无日志记录';
      pre.appendChild(em);
    } else {
      pre.appendChild(frag);
      pre.scrollTop = pre.scrollHeight;
    }
  }

  function appendOrRenderLog(line) {
    const pre = $('logPre');
    if (!pre || !logMatches(line)) return;
    const empty = pre.querySelector('.log-empty');
    if (empty) empty.remove();
    const atBottom = pre.scrollHeight - pre.scrollTop - pre.clientHeight < 28;
    pre.appendChild(buildLogLineNode(line));
    if (atBottom) pre.scrollTop = pre.scrollHeight;
  }

  // ==================== NAVIGATION & BREADCRUMB ====================
  const TAB_TITLES = { status: '状态', accounts: '账号', selfservice: '自助服务', logs: '日志', settings: '设置' };
  const SUB_TITLES = { general: '常规', network: '网络与门户', system: '迁移与诊断' };

  function updateCrumb() {
    const el = $('pageCrumb');
    if (!el) return;
    if (state.activeTab === 'settings') {
      const subName = SUB_TITLES[state.settingsSub] || '常规';
      el.innerHTML = `<span class="crumb-root">设置</span><span class="crumb-sep">/</span>${esc(subName)}`;
    } else {
      el.textContent = TAB_TITLES[state.activeTab] || '状态';
    }
  }

  function switchSettingsSub(sub) {
    const s = ['general', 'network', 'system'].includes(sub) ? sub : 'general';
    state.settingsSub = s;
    const nav = $('settingsSubNav');
    if (nav) {
      nav.querySelectorAll('button').forEach((b) => {
        const on = b.dataset.sub === s;
        b.classList.toggle('on', on);
        b.setAttribute('aria-selected', String(on));
      });
    }
    ['general', 'network', 'system'].forEach((k) => {
      const sec = $(`set-${k}`);
      if (sec) sec.hidden = k !== s;
    });
    if (s === 'network') ensurePresetsLoaded();
    updateCrumb();
    const bar = $('cfgDirtyBar');
    if (bar) bar.hidden = !(state.cfgDirty && state.activeTab === 'settings' && s === 'network');
  }

  function switchTab(tab, sub) {
    state.activeTab = tab;
    $('mainNav').querySelectorAll('button[data-tab]').forEach((b) => {
      const on = b.dataset.tab === tab;
      b.classList.toggle('on', on);
      b.setAttribute('aria-selected', String(on));
    });
    const setBtn = $('navSettingsBtn');
    if (setBtn) {
      const on = tab === 'settings';
      setBtn.classList.toggle('on', on);
      setBtn.setAttribute('aria-selected', String(on));
    }
    ['status', 'accounts', 'selfservice', 'settings', 'logs'].forEach((t) => {
      $(`tab-${t}`).hidden = t !== tab;
    });
    const subNav = $('settingsSubNav');
    if (subNav) subNav.hidden = tab !== 'settings';
    if (tab === 'logs') renderLogsTab();
    if (tab === 'selfservice') {
      renderSelfService();
      if (state.config?.self_service_url && !state.selfService && !state.ssLoading) {
        refreshSelfService();
      }
    }
    if (tab === 'settings') {
      switchSettingsSub(sub || state.settingsSub || 'general');
    } else {
      updateCrumb();
    }
    const bar = $('cfgDirtyBar');
    if (bar) bar.hidden = !(state.cfgDirty && tab === 'settings' && state.settingsSub === 'network');
    syncTrafficTimer();
  }

  // ==================== BIND EVENTS ====================
  function bindPanelEvents() {
    $('pActionBtn').addEventListener('click', async () => {
      const online = state.status?.state === 'online';
      try {
        await api(online ? '/api/logout' : '/api/login', { method: 'POST', body: online ? {} : { force: false } });
      } catch (e) { toast(e.message); }
    });
    $('pAccRow').addEventListener('click', () => togglePanelAcc());
    $('pBalRow').addEventListener('click', () => refreshSelfService());
    $('pOpenMain').addEventListener('click', () => {
      if (!postHost('open-main')) {
        location.href = `${location.pathname}?token=${encodeURIComponent(TOKEN)}&mode=window`;
      }
    });
    $('pQuit').addEventListener('click', async () => {
      try { await api('/api/quit', { method: 'POST', body: {} }); } catch (_) {}
      postHost('close');
    });
    window.addEventListener('keydown', (e) => {
      if (e.key === 'Escape') postHost('close');
    });
    if (typeof ResizeObserver !== 'undefined') {
      new ResizeObserver(() => notifyPanelResize()).observe($('panelWrap'));
    }
  }

  function bindWindowEvents() {
    initBoolSegs();

    const nativeHost = !!(window.ipc && typeof window.ipc.postMessage === 'function');
    const shell = $('winShell');
    if (nativeHost) {
      $('winCtls').hidden = false;
      $('wPinBtn').hidden = false;
    } else {
      shell.classList.add('no-native');
    }

    // Frameless window drag, double-click maximize & 8-way resize
    document.querySelectorAll('.win-drag').forEach((bar) => {
      bar.addEventListener('mousedown', (e) => {
        if (e.button !== 0 || !nativeHost) return;
        if (e.target.closest('button, input, select, a, .sub-seg')) return;
        postHost('win-drag');
      });
      bar.addEventListener('dblclick', (e) => {
        if (!nativeHost) return;
        if (e.target.closest('button, input, select, a, .sub-seg')) return;
        postHost('win-maximize');
      });
    });
    document.querySelectorAll('.rz[data-resize]').forEach((el) => {
      el.addEventListener('mousedown', (e) => {
        if (e.button !== 0 || !nativeHost) return;
        e.preventDefault();
        postHost(`win-resize:${el.dataset.resize}`);
      });
    });
    $('wMinBtn')?.addEventListener('click', () => postHost('win-minimize'));
    $('wMaxBtn')?.addEventListener('click', () => postHost('win-maximize'));
    $('wCloseBtn')?.addEventListener('click', () => postHost('close'));
    $('wPinBtn')?.addEventListener('click', () => postHost('win-pin'));

    window.__cnWinState = (ws) => {
      if (!ws) return;
      const max = !!ws.maximized;
      shell.classList.toggle('maximized', max);
      const maxIcon = $('wMaxIcon');
      if (maxIcon) {
        maxIcon.innerHTML = max
          ? '<path d="M3.5 4.2V2.6a.6.6 0 0 1 .6-.6h5.3a.6.6 0 0 1 .6.6v5.3a.6.6 0 0 1-.6.6H7.8M2.6 4.2h5.2a.6.6 0 0 1 .6.6v5.2a.6.6 0 0 1-.6.6H2.6a.6.6 0 0 1-.6-.6V4.8a.6.6 0 0 1 .6-.6Z" fill="none" stroke="currentColor" stroke-width="1.1"/>'
          : '<rect x="2" y="2" width="8" height="8" rx="1.2" fill="none" stroke="currentColor" stroke-width="1.15"/>';
      }
      const pinBtn = $('wPinBtn');
      if (pinBtn) {
        pinBtn.classList.toggle('pinned', !!ws.pinned);
        pinBtn.setAttribute('aria-pressed', String(!!ws.pinned));
      }
    };

    // Collapsible left sidebar
    const setSideCollapsed = (c) => {
      shell.classList.toggle('side-collapsed', c);
      try { localStorage.setItem('cn_side_collapsed', c ? '1' : '0'); } catch (_) {}
    };
    try {
      if (localStorage.getItem('cn_side_collapsed') === '1') shell.classList.add('side-collapsed');
    } catch (_) {}
    $('sideCollapseBtn')?.addEventListener('click', () => setSideCollapsed(true));
    $('sideExpandBtn')?.addEventListener('click', () => setSideCollapsed(false));

    $('mainNav').querySelectorAll('button[data-tab]').forEach((b) => {
      b.addEventListener('click', () => switchTab(b.dataset.tab));
    });
    $('navSettingsBtn')?.addEventListener('click', () => switchTab('settings'));
    $('sideStatusBtn')?.addEventListener('click', () => switchTab('status'));
    $('settingsSubNav')?.querySelectorAll('button[data-sub]').forEach((b) => {
      b.addEventListener('click', () => switchSettingsSub(b.dataset.sub));
    });

    $('wRefreshBtn').addEventListener('click', async () => {
      const btn = $('wRefreshBtn');
      btn.classList.add('spin');
      try {
        if (state.activeTab === 'selfservice' && state.config?.self_service_url) {
          await refreshSelfService();
        } else {
          state.status = await api('/api/status?sync=1');
          renderStatusTab();
        }
      } catch (e) { toast(e.message); }
      finally { setTimeout(() => btn.classList.remove('spin'), 400); }
    });

    $('sActionBtn').addEventListener('click', async () => {
      const online = state.status?.state === 'online';
      try {
        await api(online ? '/api/logout' : '/api/login', { method: 'POST', body: online ? {} : { force: false } });
      } catch (e) { toast(e.message); }
    });
    $('sRecheckBtn').addEventListener('click', async () => {
      try {
        await api('/api/login', { method: 'POST', body: { force: false } });
        toast('已触发重新检测');
      } catch (e) { toast(e.message); }
    });
    $('sAccRow').addEventListener('click', () => toggleStatusAcc());
    $('sIpRow').addEventListener('click', async () => {
      const ip = state.status?.ip;
      if (!ip) return;
      try {
        await navigator.clipboard.writeText(ip);
        toast(`已复制 ${ip}`);
      } catch (_) { toast(ip); }
    });
    $('sTrafficRow').addEventListener('click', () => {
      state.sparkOpen = !state.sparkOpen;
      $('sTrafficRow').setAttribute('aria-expanded', String(state.sparkOpen));
      $('sTrafficFold').classList.toggle('open', state.sparkOpen);
      if (state.sparkOpen) renderStatusTraffic();
    });
    $('sPortalRow').addEventListener('click', () => switchTab('settings', 'network'));

    $('ssRefreshBtn').addEventListener('click', () => refreshSelfService());
    $('ssGoSettingsBtn').addEventListener('click', () => {
      switchTab('settings', 'network');
      setTimeout(() => $('cfgSelfUrl').focus(), 100);
    });
    const submitCap = () => {
      const code = $('ssCaptchaInput').value.trim();
      if (!code) { toast('请输入验证码'); return; }
      refreshSelfService(code);
    };
    $('ssCaptchaSubmit').addEventListener('click', submitCap);
    $('ssCaptchaInput').addEventListener('keydown', (e) => { if (e.key === 'Enter') submitCap(); });
    const reloadCap = async () => {
      try {
        const res = await api('/api/selfservice/captcha', { method: 'POST', body: {} });
        state.selfService = res;
        renderSelfService();
      } catch (e) { toast(e.message); }
    };
    $('ssCaptchaReload').addEventListener('click', reloadCap);
    $('ssCaptchaImg').addEventListener('click', reloadCap);
    $('ssCaptchaImg').addEventListener('error', () => {
      $('ssCaptchaImg').hidden = true;
      $('ssCaptchaFallback').hidden = false;
    });
    $('ssCaptchaFallback').addEventListener('click', reloadCap);

    // Accounts
    $('accAddBtn').addEventListener('click', () => {
      state.addingNew = !state.addingNew;
      state.editingIdx = -1;
      renderAccountsTab();
      const fold = $('accNewFold');
      if (state.addingNew) {
        $('accNewCard').innerHTML = buildAccountEditor({ carrier: state.carrierOptions[0]?.[0] || '校园网' }, true);
        wireEditor($('accNewCard'), -1);
        fold.classList.add('open');
        setTimeout(() => $('accNewCard').querySelector('[data-f="id"]')?.focus(), 60);
      } else {
        fold.classList.remove('open');
      }
    });

    // Settings
    const ps = $('presetSearch');
    ps.addEventListener('focus', async () => {
      await ensurePresetsLoaded();
      renderPresetResults(ps.value);
    });
    ps.addEventListener('input', () => renderPresetResults(ps.value));
    document.addEventListener('click', (e) => {
      if (!e.target.closest('#presetSearch') && !e.target.closest('#presetResults')) {
        $('presetResults').hidden = true;
      }
    });

    $('discRunBtn').addEventListener('click', async () => {
      const btn = $('discRunBtn');
      btn.disabled = true;
      btn.textContent = '探测中…';
      try {
        const res = await api('/api/discover', {
          method: 'POST',
          body: { portal_hint: $('discHint').value.trim(), apply: false },
        });
        state.lastDiscovery = res;
        renderDiscoveryResult(res);
      } catch (e) { toast(e.message); }
      finally { btn.disabled = false; btn.textContent = '开始探测'; }
    });

    ['cfgHost', 'cfgScheme', 'cfgPort', 'cfgProtocol', 'cfgHttpMethod', 'cfgPrefix',
      'cfgInsecureTls', 'cfgSelfUrl', 'cfgLoginMethod', 'cfgTerminalType', 'cfgJsVersion',
      'cfgSendIpm', 'cfgAcIp', 'cfgAcName', 'cfgUserIp', 'cfgUserMac',
      'cfgInterval', 'cfgRetry', 'cfgWait'].forEach((id) => {
      $(id).addEventListener('change', () => setCfgDirty(true));
      if ($(id).tagName === 'INPUT' && $(id).type !== 'checkbox') {
        $(id).addEventListener('input', () => setCfgDirty(true));
      }
    });

    // Instant-apply desktop notification toggle in Settings / General
    $('cfgNotify').addEventListener('change', async () => {
      const want = $('cfgNotify').checked;
      try {
        const res = await api('/api/config', { method: 'POST', body: { notify_enabled: want } });
        state.config = res.config;
        toast(want ? '已开启状态变化通知' : '已关闭状态变化通知');
      } catch (e) {
        $('cfgNotify').checked = !want;
        syncBoolSeg('cfgNotify');
        toast(e.message, 3200);
      }
    });

    $('cfgDirtySaveBtn')?.addEventListener('click', () => $('cfgSaveBtn').click());
    $('cfgSaveBtn').addEventListener('click', async () => {
      const btn = $('cfgSaveBtn');
      btn.disabled = true;
      try {
        const patch = {
          portal_host: $('cfgHost').value.trim(),
          portal_scheme: $('cfgScheme').value,
          portal_port: Number($('cfgPort').value) || 0,
          protocol: $('cfgProtocol').value,
          http_method: $('cfgHttpMethod').value,
          account_prefix: $('cfgPrefix').value.trim(),
          insecure_tls: $('cfgInsecureTls').checked,
          self_service_url: $('cfgSelfUrl').value.trim(),
          login_method: Number($('cfgLoginMethod').value) || 0,
          terminal_type: Number($('cfgTerminalType').value) || 1,
          js_version: $('cfgJsVersion').value.trim() || '4.1.3',
          send_ipm: $('cfgSendIpm').checked,
          wlan_ac_ip: $('cfgAcIp').value.trim(),
          wlan_ac_name: $('cfgAcName').value.trim(),
          wlan_user_ip: $('cfgUserIp').value.trim(),
          wlan_user_mac: $('cfgUserMac').value.trim(),
          interval_seconds: Number($('cfgInterval').value) || 60,
          login_retry_count: Number($('cfgRetry').value) || 3,
          post_login_wait_sec: Number($('cfgWait').value) || 45,
          notify_enabled: $('cfgNotify').checked,
        };
        const res = await api('/api/config', { method: 'POST', body: patch });
        state.config = res.config;
        fillConfigForm();
        renderAllStatus();
        renderSelfService();
        toast('设置已保存并生效');
      } catch (e) { toast(e.message); }
      finally { btn.disabled = false; }
    });

    // Serialize rapid instant-apply preference patches (theme / accent / scale) so SSE never races.
    let prefQueue = Promise.resolve();
    const enqueuePrefPatch = (patch) => {
      prefQueue = prefQueue.then(async () => {
        try {
          const res = await api('/api/config', { method: 'POST', body: patch });
          state.config = res.config;
        } catch (e) { toast(e.message); }
      });
      return prefQueue;
    };

    $('themeSeg').querySelectorAll('button').forEach((b) => {
      b.addEventListener('click', () => {
        const t = b.dataset.themeOpt;
        applyTheme(t);
        enqueuePrefPatch({ ui_theme: t });
      });
    });

    $('accentDots').querySelectorAll('button').forEach((b) => {
      b.addEventListener('click', () => {
        const a = b.dataset.accentOpt;
        applyAccent(a);
        enqueuePrefPatch({ ui_accent: a });
      });
    });

    $('scaleSeg').querySelectorAll('button').forEach((b) => {
      b.addEventListener('click', () => {
        const s = Number(b.dataset.scaleOpt) || 100;
        applyScale(s);
        enqueuePrefPatch({ ui_font_scale: s });
      });
    });

    const hasNativeHost = !!(window.ipc && typeof window.ipc.postMessage === 'function');

    window.__cnAutostartResult = (res) => {
      if (!res) return;
      state.autostart = !!res.enabled;
      $('autostartToggle').checked = state.autostart;
      syncBoolSeg('autostartToggle');
      if (res.silent) return;
      if (res.ok) {
        toast(state.autostart ? '已开启开机自启' : '已关闭开机自启');
      } else {
        toast(res.error || '更新开机自启失败', 3200);
      }
    };

    $('autostartToggle').addEventListener('change', async () => {
      const want = $('autostartToggle').checked;
      if (state.mode === 'service' && hasNativeHost) {
        postHost(`autostart-set:${want ? '1' : '0'}`);
        return;
      }
      try {
        const res = await api('/api/autostart', { method: 'POST', body: { enabled: want } });
        state.autostart = !!res.enabled;
        $('autostartToggle').checked = state.autostart;
        syncBoolSeg('autostartToggle');
        toast(state.autostart ? '已开启开机自启' : '已关闭开机自启');
      } catch (e) {
        $('autostartToggle').checked = !want;
        syncBoolSeg('autostartToggle');
        toast(e.message, 3200);
      }
    });

    $('serviceActionBtn').addEventListener('click', async () => {
      const installed = !!state.service?.installed;
      const btn = $('serviceActionBtn');
      btn.disabled = true;
      btn.textContent = installed ? '卸载中…' : '安装中…';
      try {
        const res = await api(installed ? '/api/service/uninstall' : '/api/service/install', { method: 'POST', body: {} });
        state.service = res.service || state.service;
        renderSystemSettings();
        toast(res.message || '操作完成', 3500);
      } catch (e) {
        toast(e.message, 3500);
      } finally {
        btn.disabled = false;
        renderSystemSettings();
      }
    });

    window.__cnNotifyResult = (res) => {
      const btn = $('notifyTestBtn');
      if (btn) { btn.disabled = false; btn.textContent = '测试…'; }
      if (res && res.ok) {
        toast('已发送测试通知');
      } else {
        toast((res && res.error) || '发送测试通知失败', 3800);
      }
    };

    $('notifyTestBtn').addEventListener('click', async () => {
      const btn = $('notifyTestBtn');
      btn.disabled = true;
      btn.textContent = '发送中…';
      if (state.mode === 'service' && hasNativeHost) {
        postHost('notify-test');
        return;
      }
      try {
        await api('/api/notify/test', { method: 'POST', body: {} });
        toast('已发送测试通知');
      } catch (e) { toast(e.message, 3800); }
      finally { btn.disabled = false; btn.textContent = '测试…'; }
    });

    async function handleMigrateResponse(res) {
      const btn = $('migrateBtn');
      const browseBtn = $('migrateBrowseBtn');
      try {
        if (res && res.ok) {
          const accMsg = res.imported_accounts ? '配置与账号已重载' : '配置已重载';
          toast(`导入完成（${accMsg}）`, 3200);
          await bootstrap();
        } else {
          toast((res && res.error) || '导入失败', 3800);
        }
      } finally {
        if (btn) btn.disabled = false;
        if (browseBtn) browseBtn.disabled = false;
      }
    }

    window.__cnMigrateResult = (res) => { handleMigrateResponse(res); };

    async function runMigrate(dir) {
      const btn = $('migrateBtn');
      const browseBtn = $('migrateBrowseBtn');
      btn.disabled = true;
      if (browseBtn) browseBtn.disabled = true;
      if (state.mode === 'service' && hasNativeHost) {
        postHost(`migrate-from:${dir}`);
        return;
      }
      try {
        const res = await api('/api/migrate', { method: 'POST', body: { from_dir: dir } });
        await handleMigrateResponse(res);
      } catch (e) {
        toast(e.message, 3800);
        btn.disabled = false;
        if (browseBtn) browseBtn.disabled = false;
      }
    }

    const browseBtn = $('migrateBrowseBtn');
    if (browseBtn && hasNativeHost) {
      browseBtn.hidden = false;
      browseBtn.addEventListener('click', () => {
        browseBtn.disabled = true;
        $('migrateBtn').disabled = true;
        postHost(`pick-folder:browse:${$('migrateDir').value.trim()}`);
      });
    }

    window.__cnFolderPicked = async (res) => {
      if (browseBtn) browseBtn.disabled = false;
      $('migrateBtn').disabled = false;
      if (!res || !res.path) return;
      $('migrateDir').value = res.path;
      if (res.auto_import) {
        await runMigrate(res.path);
      }
    };

    $('migrateBtn').addEventListener('click', async () => {
      const dir = $('migrateDir').value.trim();
      if (!dir) {
        if (hasNativeHost) {
          if (browseBtn) browseBtn.disabled = true;
          $('migrateBtn').disabled = true;
          postHost('pick-folder:import:');
          return;
        }
        toast('请填写旧版目录路径');
        return;
      }
      await runMigrate(dir);
    });

    $('diagRunBtn').addEventListener('click', async () => {
      const btn = $('diagRunBtn');
      btn.disabled = true;
      btn.textContent = '诊断中…';
      try {
        const d = await api('/api/diag');
        const box = $('diagResultBox');
        box.hidden = false;
        const lines = (d.probe_results || []).map((p) => `[${p.online ? 'OK' : 'FAIL'}] ${p.url} — ${p.reason}`);
        for (const s of (d.self_check || [])) lines.push(`自检：${s}`);
        box.innerHTML = `<div class="ip-head">
          <span class="ip-title">外网：${d.online ? '已连通' : '未连通'} · 门户：${d.portal_ok ? '可达' : '不可达'}</span>
        </div><ul>${lines.map((l) => `<li class="mono">${esc(l)}</li>`).join('')}</ul>`;
      } catch (e) { toast(e.message); }
      finally { btn.disabled = false; btn.textContent = '运行诊断'; }
    });
    $('diagExportBtn').addEventListener('click', exportDiag);

    $('updateCheckBtn').addEventListener('click', async () => {
      const btn = $('updateCheckBtn');
      btn.disabled = true;
      btn.textContent = '检查中…';
      try {
        const r = await api('/api/update/check', { method: 'POST', body: {} });
        if (!r.ok) {
          $('updateSub').textContent = r.error || '检查更新失败';
          $('updateOpenBtn').hidden = true;
        } else if (r.has_update) {
          $('updateSub').textContent = `发现新版本 v${r.latest_version}（当前 v${r.current_version}）`;
          state.updateUrl = r.release_url;
          $('updateOpenBtn').hidden = false;
        } else {
          $('updateSub').textContent = `当前已是最新版本（v${r.current_version}）`;
          $('updateOpenBtn').hidden = true;
        }
      } catch (e) { toast(e.message); }
      finally { btn.disabled = false; btn.textContent = '检查更新'; }
    });
    $('updateOpenBtn').addEventListener('click', async () => {
      if (!state.updateUrl) return;
      try { await api('/api/open-url', { method: 'POST', body: { url: state.updateUrl } }); }
      catch (e) { toast(e.message); }
    });

    // Logs
    $('logFilterSeg').querySelectorAll('button').forEach((b) => {
      b.addEventListener('click', () => {
        state.logFilter = b.dataset.lvl;
        $('logFilterSeg').querySelectorAll('button').forEach((x) => x.classList.toggle('on', x === b));
        renderLogsTab();
      });
    });
    $('logSearch').addEventListener('input', () => {
      state.logQuery = $('logSearch').value.trim();
      renderLogsTab();
    });
    $('logCopyBtn').addEventListener('click', async () => {
      const txt = state.logs.filter(logMatches).join('\n');
      try { await navigator.clipboard.writeText(txt); toast('已复制日志'); }
      catch (_) { toast('复制失败'); }
    });
    $('logExportBtn').addEventListener('click', () => {
      const txt = state.logs.filter(logMatches).join('\n');
      const blob = new Blob([txt], { type: 'text/plain;charset=utf-8' });
      const a = document.createElement('a');
      a.href = URL.createObjectURL(blob);
      a.download = `halcyon-logs.txt`;
      a.click();
      setTimeout(() => URL.revokeObjectURL(a.href), 1000);
    });
  }

  // ==================== BOOTSTRAP ====================
  async function bootstrap() {
    try {
      const b = await api('/api/bootstrap');
      state.version = b.version || '3.0.0';
      state.mode = b.mode || 'user';
      state.isWindows = !!b.is_windows;
      state.status = b.status;
      state.session = b.session;
      state.config = b.config;
      state.accounts = b.accounts || [];
      state.accountsWarning = b.accounts_warning || null;
      if (b.carrier_options) state.carrierOptions = b.carrier_options;
      state.autostart = !!b.autostart;
      state.service = b.service || state.service;
      state.selfService = b.self_service || null;
      state.legacyDirs = b.legacy_dirs || [];
      state.logs = b.logs || [];

      const themeOverride = qs.get('theme');
      const theme = themeOverride || state.config?.ui_theme || 'light';
      if (themeOverride) {
        document.documentElement.dataset.theme = themeOverride;
        postHost(`theme:${themeOverride}`);
        syncThemeSeg();
      } else {
        applyTheme(theme);
      }
      if (state.config?.ui_accent) applyAccent(state.config.ui_accent);
      if (state.config?.ui_font_scale) applyScale(state.config.ui_font_scale);

      if (IS_PANEL) {
        renderPanel();
      } else {
        $('wModeBadge').hidden = state.mode !== 'service';
        if (b.presets_count) $('presetCountMeta').textContent = `${b.presets_count} 条预设`;
        renderStatusTab();
        renderSwitchLists();
        renderSelfService();
        renderAccountsTab();
        fillConfigForm();
        renderSystemSettings();
        if (state.mode === 'service') {
          postHost('autostart-query');
        }
        updateCrumb();
      }
      signalReady();
    } catch (e) {
      if (IS_PANEL) {
        $('pStateText').textContent = '无法连接后台';
        $('pDot').dataset.state = 'failed';
      } else {
        $('sStateText').textContent = '无法连接后台守护';
        $('sStateSub').textContent = e.message;
        $('sDot').dataset.state = 'failed';
      }
      signalReady();
    }
  }

  if (IS_PANEL) {
    $('panelShell').hidden = false;
    bindPanelEvents();
  } else {
    $('winShell').hidden = false;
    bindWindowEvents();
  }

  document.addEventListener('visibilitychange', () => { syncTrafficTimer(); syncCooldownTimer(); });
  window.addEventListener('pagehide', () => {
    if (trafficTimer) { clearInterval(trafficTimer); trafficTimer = null; }
    if (cdTimer) { clearInterval(cdTimer); cdTimer = null; }
    if (es) { try { es.close(); } catch (_) {} }
  });

  bootstrap().then(() => {
    connectSse();
    syncTrafficTimer();
    if (!IS_PANEL) {
      const initialTab = qs.get('tab');
      if (initialTab && ['status', 'accounts', 'selfservice', 'settings', 'logs'].includes(initialTab)) {
        switchTab(initialTab);
      }
      if (qs.get('spark') === '1') $('sTrafficRow').click();
      if (qs.get('acc') === '1') toggleStatusAcc(true);
    } else if (qs.get('acc') === '1') {
      togglePanelAcc(true);
    }
  });
})();
