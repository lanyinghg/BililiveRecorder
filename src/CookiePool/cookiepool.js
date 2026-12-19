(function () {
  'use strict';
  if (window.__cookiePoolLoaded) return;
  window.__cookiePoolLoaded = true;

  var ROOT_ID = 'cookie-pool-panel';
  var DRAFT_KEY = '__cookiePoolDraft';
  var refreshTimer = null;
  var fetching = false;
  var lastData = null;

  function apiUrl(path) {
    try {
      return new URL('../api/cookiepool/' + path, document.baseURI).href;
    } catch (e) {
      return '/api/cookiepool/' + path;
    }
  }

  function injectStyle() {
    if (document.getElementById('cp-style')) return;
    var style = document.createElement('style');
    style.id = 'cp-style';
    style.textContent = [
      '#cookie .n-input{display:none !important}',
      '#cookie-pool-panel{margin-top:16px;padding:14px 16px;border:1px solid rgba(128,128,128,.35);border-radius:8px;background:rgba(128,128,128,.07);color:inherit;font-size:13px;line-height:1.6;box-sizing:border-box;text-align:left}',
      '#cookie-pool-panel *{box-sizing:border-box}',
      '#cookie-pool-panel .cp-head{display:flex;align-items:center;justify-content:space-between;gap:8px;margin-bottom:4px}',
      '#cookie-pool-panel .cp-title{font-size:15px;font-weight:600}',
      '#cookie-pool-panel .cp-sub{font-weight:400;font-size:12px;opacity:.75;margin-left:8px}',
      '#cookie-pool-panel .cp-desc{font-size:12px;opacity:.8;margin-bottom:8px}',
      '#cookie-pool-panel .cp-msg{font-size:12px;margin:4px 0 8px;min-height:0;word-break:break-word;white-space:pre-wrap}',
      '#cookie-pool-panel .cp-msg.cp-ok{color:#18a058}',
      '#cookie-pool-panel .cp-msg.cp-err{color:#d03050}',
      '#cookie-pool-panel .cp-msg.cp-info{opacity:.85}',
      '#cookie-pool-panel .cp-list{margin-bottom:10px}',
      '#cookie-pool-panel .cp-empty{font-size:12px;opacity:.7;padding:6px 0}',
      '#cookie-pool-panel .cp-item{display:flex;justify-content:space-between;align-items:center;gap:10px;flex-wrap:wrap;padding:8px 10px;border:1px solid rgba(128,128,128,.25);border-radius:6px;margin-bottom:6px;background:rgba(128,128,128,.04)}',
      '#cookie-pool-panel .cp-item.cp-active{border-color:#2080f0;background:rgba(32,128,240,.09)}',
      '#cookie-pool-panel .cp-item-main{flex:1;min-width:220px;overflow:hidden}',
      '#cookie-pool-panel .cp-line1{display:flex;align-items:center;flex-wrap:wrap;gap:6px}',
      '#cookie-pool-panel .cp-uid{font-weight:600;font-family:Consolas,Menlo,monospace}',
      '#cookie-pool-panel .cp-uname{font-weight:500}',
      '#cookie-pool-panel .cp-line2{font-size:11px;opacity:.65;word-break:break-all;margin-top:2px;font-family:Consolas,Menlo,monospace}',
      '#cookie-pool-panel .cp-badge{display:inline-block;padding:0 6px;border-radius:3px;font-size:11px;line-height:18px;white-space:nowrap}',
      '#cookie-pool-panel .cp-badge-active{background:#2080f0;color:#fff}',
      '#cookie-pool-panel .cp-badge-ok{background:rgba(24,160,88,.18);color:#18a058}',
      '#cookie-pool-panel .cp-badge-risk{background:rgba(240,160,32,.22);color:#d08000}',
      '#cookie-pool-panel .cp-badge-invalid{background:rgba(208,48,80,.18);color:#d03050}',
      '#cookie-pool-panel .cp-item-actions{display:flex;gap:6px;flex-wrap:wrap}',
      '#cookie-pool-panel .cp-btn{border:1px solid rgba(128,128,128,.45);background:rgba(128,128,128,.10);color:inherit;border-radius:4px;padding:4px 10px;cursor:pointer;font-size:12px;line-height:1.5;font-family:inherit}',
      '#cookie-pool-panel .cp-btn:hover{background:rgba(128,128,128,.20)}',
      '#cookie-pool-panel .cp-btn:disabled{opacity:.5;cursor:not-allowed}',
      '#cookie-pool-panel .cp-btn-primary{background:#2080f0;border-color:#2080f0;color:#fff}',
      '#cookie-pool-panel .cp-btn-primary:hover{background:#4098fc}',
      '#cookie-pool-panel .cp-btn-danger{color:#d03050;border-color:rgba(208,48,80,.55)}',
      '#cookie-pool-panel .cp-btn-danger:hover{background:rgba(208,48,80,.12)}',
      '#cookie-pool-panel .cp-textarea{width:100%;min-height:74px;resize:vertical;padding:8px;border:1px solid rgba(128,128,128,.4);border-radius:4px;background:rgba(128,128,128,.08);color:inherit;font-family:Consolas,Menlo,monospace;font-size:12px;line-height:1.5;outline:none}',
      '#cookie-pool-panel .cp-textarea:focus{border-color:#2080f0}',
      '#cookie-pool-panel .cp-import-row{display:flex;align-items:center;gap:10px;margin-top:6px;flex-wrap:wrap}',
      '#cookie-pool-panel .cp-hint{font-size:11px;opacity:.65}',
      '#cookie-pool-panel .cp-events{margin-top:8px;font-size:12px;opacity:.8}',
      '#cookie-pool-panel .cp-events summary{cursor:pointer;outline:none}',
      '#cookie-pool-panel .cp-event{padding:2px 0;border-bottom:1px dashed rgba(128,128,128,.2);word-break:break-word}',
      '#cookie-pool-panel .cp-event-time{opacity:.65;margin-right:6px;font-family:Consolas,Menlo,monospace}'
    ].join('\n');
    document.head.appendChild(style);
  }

  function el(tag, className, text) {
    var node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = text;
    return node;
  }

  function formatTime(str) {
    try {
      var d = new Date(str);
      if (isNaN(d.getTime())) return '';
      var p = function (n) { return n < 10 ? '0' + n : '' + n; };
      return p(d.getHours()) + ':' + p(d.getMinutes()) + ':' + p(d.getSeconds());
    } catch (e) { return ''; }
  }

  function formatRemain(sec) {
    if (sec === null || sec === undefined) return '';
    sec = Math.max(0, Math.floor(sec));
    var m = Math.floor(sec / 60), s = sec % 60;
    if (m >= 60) { return Math.floor(m / 60) + ' 小时 ' + (m % 60) + ' 分'; }
    return m > 0 ? (m + ' 分 ' + s + ' 秒') : (s + ' 秒');
  }

  function setMsg(panel, text, kind) {
    var msg = panel.querySelector('.cp-msg');
    if (!msg) return;
    msg.textContent = text || '';
    msg.className = 'cp-msg' + (kind ? ' cp-' + kind : '');
  }

  function buildPanel() {
    var panel = el('div');
    panel.id = ROOT_ID;

    var head = el('div', 'cp-head');
    var titleWrap = el('div', 'cp-title');
    titleWrap.appendChild(document.createTextNode('多账号 Cookie 池'));
    var sub = el('span', 'cp-sub');
    sub.style.marginLeft = '8px';
    titleWrap.appendChild(sub);
    head.appendChild(titleWrap);
    var refreshBtn = el('button', 'cp-btn', '刷新');
    refreshBtn.type = 'button';
    refreshBtn.addEventListener('click', function () { refresh(true); });
    head.appendChild(refreshBtn);
    panel.appendChild(head);

    var desc = el('div', 'cp-desc', '导入 Cookie 时按 DedeUserID 识别账号：已存在则覆盖，不存在则新增。当前 Cookie 被风控或失效导致无法录制时，会自动切换到下一个可用账号并刷新房间。');
    panel.appendChild(desc);

    var msg = el('div', 'cp-msg');
    panel.appendChild(msg);

    var list = el('div', 'cp-list');
    panel.appendChild(list);

    var importWrap = el('div', 'cp-import');
    var ta = el('textarea', 'cp-textarea');
    ta.placeholder = '粘贴 Cookie（每行一个，可一次导入多个；需包含 DedeUserID 与 SESSDATA）';
    ta.spellcheck = false;
    ta.value = window[DRAFT_KEY] || '';
    ta.addEventListener('input', function () { window[DRAFT_KEY] = ta.value; });
    importWrap.appendChild(ta);
    var row = el('div', 'cp-import-row');
    var importBtn = el('button', 'cp-btn cp-btn-primary', '导入 Cookie');
    importBtn.type = 'button';
    importBtn.addEventListener('click', function () { doImport(panel); });
    row.appendChild(importBtn);
    row.appendChild(el('span', 'cp-hint', '支持直接粘贴浏览器复制出来的整段 Cookie；导入后会立即校验账号并显示状态'));
    importWrap.appendChild(row);
    panel.appendChild(importWrap);

    var events = el('div', 'cp-events');
    panel.appendChild(events);

    panel.addEventListener('click', function (ev) {
      var target = ev.target;
      if (!target || !target.getAttribute) return;
      var action = target.getAttribute('data-cp-action');
      var uid = target.getAttribute('data-cp-uid');
      if (!action || !uid) return;
      if (action === 'activate') doAction(panel, 'activate', { uid: Number(uid) });
      else if (action === 'delete') {
        if (window.confirm('确定要删除 UID ' + uid + ' 的 Cookie 吗？')) {
          doAction(panel, 'delete', { uid: Number(uid) });
        }
      } else if (action === 'test') doAction(panel, 'test', { uid: Number(uid) });
    });

    return panel;
  }

  async function doImport(panel) {
    var ta = panel.querySelector('.cp-textarea');
    var text = ta ? ta.value : '';
    if (!text || !text.trim()) {
      setMsg(panel, '请先粘贴 Cookie', 'err');
      return;
    }
    var btn = panel.querySelector('.cp-btn-primary');
    if (btn) btn.disabled = true;
    setMsg(panel, '正在导入并校验 Cookie…', 'info');
    try {
      var resp = await fetch(apiUrl('import'), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        credentials: 'same-origin',
        body: JSON.stringify({ cookie: text })
      });
      var data = await resp.json();
      if (data && data.accounts) {
        render(panel, data);
      }
      var lines = [];
      if (data && data.importResults && data.importResults.length) {
        data.importResults.forEach(function (r) {
          if (r.ok) {
            lines.push((r.action === 'updated' ? '覆盖' : '新增') + ' UID ' + r.uid + (r.uname ? '（' + r.uname + '）' : '') + (r.message && r.message.indexOf('校验未通过') >= 0 ? '：' + r.message : ''));
          } else {
            lines.push('失败：' + (r.message || ('UID ' + r.uid)));
          }
        });
      }
      var ok = data && data.ok;
      var summary = data && data.message ? data.message : (ok ? '导入完成' : '导入失败');
      var detail = lines.length ? ('\n' + lines.join('\n')) : '';
      setMsg(panel, summary + detail, ok ? 'ok' : 'err');
      if (ok && ta) {
        ta.value = '';
        window[DRAFT_KEY] = '';
      }
      refresh(false);
    } catch (err) {
      setMsg(panel, '导入失败：' + (err && err.message ? err.message : err), 'err');
    } finally {
      if (btn) btn.disabled = false;
    }
  }

  async function doAction(panel, action, payload) {
    setMsg(panel, action === 'activate' ? '正在切换…' : action === 'delete' ? '正在删除…' : '正在测试…', 'info');
    try {
      var resp = await fetch(apiUrl(action), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        credentials: 'same-origin',
        body: JSON.stringify(payload)
      });
      var data = await resp.json();
      if (data && data.accounts) {
        render(panel, data);
      }
      var kind = data && data.ok ? 'ok' : 'err';
      var text = data && data.message ? data.message : (data && data.ok ? '操作成功' : '操作失败');
      if (action === 'test' && data && data.testResult) {
        text = (data.testResult.ok ? '校验通过' : '校验未通过') + '：UID ' + data.testResult.uid + (data.testResult.uname ? '（' + data.testResult.uname + '）' : '') + ' — ' + data.testResult.message;
      }
      setMsg(panel, text, kind);
      refresh(false);
    } catch (err) {
      setMsg(panel, '操作失败：' + (err && err.message ? err.message : err), 'err');
    }
  }

  function render(panel, data) {
    lastData = data;
    var sub = panel.querySelector('.cp-sub');
    if (sub) {
      var count = data.accounts ? data.accounts.length : 0;
      sub.textContent = count > 0 ? ('共 ' + count + ' 个账号 · 当前 UID ' + data.activeUid) : '暂无账号';
    }
    var list = panel.querySelector('.cp-list');
    if (!list) return;
    list.textContent = '';
    if (!data.accounts || !data.accounts.length) {
      list.appendChild(el('div', 'cp-empty', '还没有导入任何 Cookie。粘贴 Cookie 后点击「导入 Cookie」即可新增，旧的单 Cookie 输入框已停用。'));
    } else {
      data.accounts.forEach(function (acc) {
        var item = el('div', 'cp-item' + (acc.active ? ' cp-active' : ''));

        var main = el('div', 'cp-item-main');
        var line1 = el('div', 'cp-line1');
        line1.appendChild(el('span', 'cp-uid', 'UID ' + acc.uid));
        line1.appendChild(el('span', 'cp-uname', acc.uname || '（未获取到昵称）'));
        if (acc.active) line1.appendChild(el('span', 'cp-badge cp-badge-active', '当前使用'));
        var badge = el('span', 'cp-badge cp-badge-' + (acc.status || 'ok'), acc.statusText || '');
        line1.appendChild(badge);
        main.appendChild(line1);

        var info = acc.cookiePreview || '';
        if (acc.lastCheckMessage) info += (info ? ' · ' : '') + acc.lastCheckMessage;
        if (acc.lastError) info += (info ? ' · ' : '') + '最近错误：' + acc.lastError;
        main.appendChild(el('div', 'cp-line2', info));
        item.appendChild(main);

        var actions = el('div', 'cp-item-actions');
        if (!acc.active) {
          var btnAct = el('button', 'cp-btn', '设为当前');
          btnAct.type = 'button';
          btnAct.setAttribute('data-cp-action', 'activate');
          btnAct.setAttribute('data-cp-uid', String(acc.uid));
          actions.appendChild(btnAct);
        }
        var btnTest = el('button', 'cp-btn', '测试');
        btnTest.type = 'button';
        btnTest.setAttribute('data-cp-action', 'test');
        btnTest.setAttribute('data-cp-uid', String(acc.uid));
        actions.appendChild(btnTest);

        var btnDel = el('button', 'cp-btn cp-btn-danger', '删除');
        btnDel.type = 'button';
        btnDel.setAttribute('data-cp-action', 'delete');
        btnDel.setAttribute('data-cp-uid', String(acc.uid));
        actions.appendChild(btnDel);
        item.appendChild(actions);

        list.appendChild(item);
      });
    }

    var eventsBox = panel.querySelector('.cp-events');
    if (eventsBox) {
      eventsBox.textContent = '';
      var events = data.events || [];
      if (events.length) {
        var details = document.createElement('details');
        var summary = document.createElement('summary');
        summary.textContent = '切换 / 风控记录（' + events.length + '）';
        details.appendChild(summary);
        events.slice(0, 12).forEach(function (ev) {
          var row = el('div', 'cp-event');
          row.appendChild(el('span', 'cp-event-time', formatTime(ev.time)));
          row.appendChild(document.createTextNode(ev.message || ''));
          details.appendChild(row);
        });
        eventsBox.appendChild(details);
      }
    }
  }

  async function refresh(showTip) {
    var panel = document.getElementById(ROOT_ID);
    if (!panel) return;
    if (fetching) return;
    fetching = true;
    try {
      var resp = await fetch(apiUrl('accounts'), { credentials: 'same-origin', cache: 'no-store' });
      var data = await resp.json();
      if (data && data.accounts) {
        render(panel, data);
        if (showTip) setMsg(panel, '已刷新', 'info');
      }
    } catch (e) {
      if (showTip) setMsg(panel, '刷新失败：' + (e && e.message ? e.message : e), 'err');
    } finally {
      fetching = false;
    }
  }

  function mount() {
    if (!document.body) return;
    var box = document.getElementById('cookie');
    if (!box) return;
    var existing = document.getElementById(ROOT_ID);
    if (existing) {
      if (existing.parentNode !== box) box.appendChild(existing);
      return;
    }
    injectStyle();
    // 隐藏旧的单 Cookie 输入框
    try {
      Array.prototype.forEach.call(box.children, function (child) {
        if (child.id === ROOT_ID) return;
        if (child.querySelector && child.querySelector('input, textarea')) {
          child.style.display = 'none';
        }
      });
    } catch (e) { /* ignore */ }
    var panel = buildPanel();
    box.appendChild(panel);
    refresh(false);
  }

  function start() {
    injectStyle();
    mount();
    var scheduled = false;
    var observer = new MutationObserver(function () {
      if (scheduled) return;
      scheduled = true;
      setTimeout(function () {
        scheduled = false;
        mount();
      }, 120);
    });
    observer.observe(document.documentElement, { childList: true, subtree: true });
    refreshTimer = setInterval(function () {
      if (document.visibilityState === 'hidden') return;
      mount();
      if (document.getElementById(ROOT_ID)) refresh(false);
    }, 4000);
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', start);
  } else {
    start();
  }
})();
