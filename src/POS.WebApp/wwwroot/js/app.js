const FKEY_LIST = ['F1','F2','F3','F4','F5','F6','F7','F8','F9','F10','F11','F12'];
const HELD_CARTS_KEY = 'pharmacypos_held_carts';

const DEFAULT_SHORTCUTS = {
  F1: 'FocusBarcode',
  F2: 'FocusSearch',
  F3: 'ChangeQty',
  F4: 'ToggleUnit',
  F5: 'CycleDiscount',
  F6: 'HoldCart',
  F7: 'RecallCart',
  F8: 'RemoveCartItem',
  F9: 'FocusPatientRx',
  F10: 'ClearCart',
  F11: 'TenderCash',
  F12: 'SubmitOrComplete'
};

const SHORTCUT_ACTIONS = [
  { id: 'FocusBarcode', settings: 'Focus Barcode / Refresh Queue', pos: 'Barcode', desk: 'Refresh Q', cls: '' },
  { id: 'FocusSearch', settings: 'Item Lookup / Cycle Queue Filter', pos: 'Search', desk: 'Filter Q', cls: '' },
  { id: 'ChangeQty', settings: 'Change Qty / Focus Manual SI#', pos: 'Qty', desk: 'Manual SI', cls: '' },
  { id: 'ToggleUnit', settings: 'Toggle Unit (Base/Pack) / Pay Method', pos: 'Unit', desk: 'Pay Type', cls: '' },
  { id: 'CycleDiscount', settings: 'SC/PWD Discount / Cycle Pay Method', pos: 'SC/PWD', desk: 'Pay Cycle', cls: '' },
  { id: 'HoldCart', settings: 'Hold Order / Filter Unpaid', pos: 'Hold', desk: 'Unpaid', cls: '' },
  { id: 'RecallCart', settings: 'Recall Held Order / Active Queue', pos: 'Recall', desk: 'Active Q', cls: '' },
  { id: 'RemoveCartItem', settings: 'Remove Item / Void Order (Admin)', pos: 'Del Item', desk: 'Void', cls: 'danger' },
  { id: 'FocusPatientRx', settings: 'Patient & Rx / Manual SI#', pos: 'Patient/Rx', desk: 'Manual SI', cls: '' },
  { id: 'ClearCart', settings: 'New/Clear Order / Call Queue #', pos: 'Clear', desk: 'Call Q#', cls: '' },
  { id: 'TenderCash', settings: 'Cash Tender / Focus Amount', pos: 'Queue Tip', desk: 'Cash', cls: 'primary' },
  { id: 'TenderNonCash', settings: 'Card / E-Wallet Tender (Desk)', pos: 'Queue Tip', desk: 'Card/EW', cls: '' },
  { id: 'SubmitOrComplete', settings: 'Send to Queue / Accept & Complete', pos: 'Send Q', desk: 'Complete', cls: 'primary' },
  { id: 'CallQueue', settings: 'Call Queue # (Desk)', pos: 'Call Q#', desk: 'Call Q#', cls: '' },
  { id: 'VoidOrder', settings: 'Void Order (Admin Desk)', pos: 'Del Item', desk: 'Void', cls: 'danger' },
  { id: 'MarkCompleted', settings: 'Mark Order Completed (Desk)', pos: 'Send Q', desk: 'Mark Done', cls: 'primary' },
  { id: 'Disabled', settings: 'Disabled (None)', pos: '-', desk: '-', cls: 'disabled' }
];

function loadHeldCarts() {
  try { return JSON.parse(sessionStorage.getItem(HELD_CARTS_KEY) || '[]'); }
  catch { return []; }
}

function saveHeldCarts(list) {
  state.heldCarts = list;
  try { sessionStorage.setItem(HELD_CARTS_KEY, JSON.stringify(list)); } catch { /* ignore */ }
  const badge = $('pos-held-badge');
  if (badge) {
    badge.textContent = `Held: ${list.length}`;
    badge.classList.toggle('hidden', list.length === 0);
  }
}

let state = {
  user: null,
  settings: null,
  medicines: [],
  cart: [],
  selectedCartIndex: -1,
  heldCarts: loadHeldCarts(),
  activeTab: 'pos',
  deskFilter: 'active',
  deskOrders: [],
  selectedOrder: null,
  deskPollTimer: null
};

const $ = (id) => document.getElementById(id);
const money = (v) => `PHP ${Number(v || 0).toLocaleString('en-PH', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;
const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;' }[c]));

function toast(msg, type = 'ok') {
  const el = $('toast');
  el.textContent = msg;
  el.className = `toast ${type}`;
  el.classList.remove('hidden');
  clearTimeout(window.__toastTimer);
  window.__toastTimer = setTimeout(() => el.classList.add('hidden'), 3500);
}

async function api(url, opts = {}) {
  const res = await fetch(url, {
    credentials: 'same-origin',
    headers: { 'Content-Type': 'application/json', ...(opts.headers || {}) },
    ...opts
  });
  if (res.status === 401 && url !== '/api/auth/login' && url !== '/api/auth/me') {
    stopDeskPolling();
    showLogin();
    throw new Error('Session expired. Please sign in again.');
  }
  const ct = res.headers.get('content-type') || '';
  const data = ct.includes('application/json') ? await res.json() : await res.text();
  if (!res.ok) {
    throw new Error((data && data.error) || (typeof data === 'string' && data) || `Request failed (${res.status})`);
  }
  return data;
}

function showSetup() {
  stopDeskPolling();
  $('setup-screen').classList.remove('hidden');
  $('login-screen').classList.add('hidden');
  $('app-shell').classList.add('hidden');
}

function showLogin() {
  stopDeskPolling();
  $('setup-screen').classList.add('hidden');
  $('login-screen').classList.remove('hidden');
  $('app-shell').classList.add('hidden');
}

function showApp() {
  $('setup-screen').classList.add('hidden');
  $('login-screen').classList.add('hidden');
  $('app-shell').classList.remove('hidden');
}

async function boot() {
  $('rep-date').value = new Date().toISOString().slice(0, 10);
  const nextYear = new Date(); nextYear.setFullYear(nextYear.getFullYear() + 1);
  $('grn-expiry').value = nextYear.toISOString().slice(0, 10);

  const health = await api('/api/health');
  $('login-store-name').textContent = health.storeName || 'PharmacyPOS';
  if (!health.initialized) {
    showSetup();
    return;
  }

  try {
    state.user = await api('/api/auth/me');
    await enterApp();
  } catch {
    showLogin();
  }
}

async function enterApp() {
  showApp();
  const role = state.user.role;
  const isCashier = role === 'Cashier';
  const isAdmin = role === 'Admin';
  $('header-user').textContent = `${state.user.username} (${role})`;

  // Strict role-based UI visibility:
  // Cashier ONLY sees Cashier POS.
  // Admin sees everything and lands on Admin Desk (Queue, Tender, Change of Bills, Void, Complete).
  $('tab-btn-desk').classList.toggle('hidden', isCashier);
  $('tab-btn-pos').classList.remove('hidden');
  $('tab-btn-inventory').classList.toggle('hidden', isCashier);
  $('tab-btn-reports').classList.toggle('hidden', isCashier);
  $('tab-btn-settings').classList.toggle('hidden', !isAdmin);
  $('header-queue-tv').classList.toggle('hidden', isCashier);
  $('nav-tabs').classList.toggle('hidden', isCashier);

  state.selectedOrder = null;
  await loadSettings();
  if (isCashier) {
    await switchTab('pos');
    await Promise.all([searchPosMedicines(), loadRecentOrders()]);
  } else {
    await switchTab('desk');
    await Promise.all([loadDeskQueue(), searchPosMedicines(), loadRecentOrders()]);
  }
}

async function switchTab(tab) {
  state.activeTab = tab;
  document.querySelectorAll('.nav-tab').forEach((b) => b.classList.toggle('active', b.dataset.tab === tab));
  ['desk', 'pos', 'inventory', 'reports', 'settings'].forEach((t) => {
    $(`tab-${t}`).classList.toggle('hidden', t !== tab);
  });

  if (tab === 'desk') {
    await loadDeskQueue();
    startDeskPolling();
  } else {
    stopDeskPolling();
  }
  if (tab === 'pos') await Promise.all([searchPosMedicines(), loadRecentOrders()]);
  if (tab === 'inventory') await loadInventory();
  if (tab === 'reports') await loadReports();
  if (tab === 'settings') { await loadSettings(); await loadUsers(); }
  renderFunctionKeyBar();
}

function startDeskPolling() {
  stopDeskPolling();
  state.deskPollTimer = setInterval(() => {
    if (state.user && state.activeTab === 'desk') {
      loadDeskQueue(true);
    }
  }, 3000);
}

function stopDeskPolling() {
  if (state.deskPollTimer) {
    clearInterval(state.deskPollTimer);
    state.deskPollTimer = null;
  }
}

function applyModeUi() {
  const s = state.settings;
  if (!s) return;
  $('header-store-name').textContent = s.storeName;
  const bir = !!s.birPosModeEnabled;
  const badge = $('mode-badge');
  badge.textContent = bir ? 'BIR POS MODE ACTIVE' : 'CORE MODE (Manual BIR Booklet)';
  badge.className = bir ? 'badge badge-bir' : 'badge badge-core';
  $('core-mode-banner').classList.toggle('hidden', bir);
  $('desk-manual-si-wrap').classList.toggle('hidden', bir);
  $('bir-reports-panel').classList.toggle('hidden', !bir);
}

async function loadSettings() {
  state.settings = await api('/api/settings');
  applyModeUi();
  const s = state.settings;
  $('set-store-name').value = s.storeName || '';
  $('set-store-addr').value = s.storeAddress || '';
  $('set-store-tin').value = s.storeTin || '';
  $('set-store-branch').value = s.storeBranchCode || '00000';
  $('set-store-phone').value = s.storePhone || '';
  $('set-vat-reg').checked = !!s.vatRegistered;
  $('set-vat-rate').value = s.vatRate ?? 0.12;
  $('set-printer-transport').value = s.printerTransport || 'Disabled';
  $('set-printer-target').value = s.printerTarget || '';
  $('set-printer-port').value = s.printerTcpPort || 9100;
  $('set-printer-width').value = s.printerPaperWidthChars || 48;
  $('set-drawer').checked = !!s.openCashDrawerOnPrint;
  $('set-bir-enabled').checked = !!s.birPosModeEnabled;
  $('set-bir-min').value = s.birMinNumber || '';
  $('set-bir-ptu').value = s.birPtuNumber || '';
  $('set-bir-ptu-date').value = s.birPtuDateIssued || '';
  $('set-bir-serial').value = s.birMachineSerial || '';
  $('set-bir-accred').value = s.birAccreditationNumber || '';
  $('set-bir-accred-date').value = s.birAccreditationDateIssued || '';
  $('set-bir-dev-name').value = s.birDeveloperName || '';
  $('set-bir-dev-tin').value = s.birDeveloperTin || '';
  $('set-bir-dev-addr').value = s.birDeveloperAddress || '';
  $('bir-last-seq').textContent = s.birLastInvoiceSequence || 0;
  $('bir-grand-total').textContent = money(s.birAccumulatingGrandTotal || 0);
  $('bir-reset-ctr').textContent = s.birResetCounter || 0;
  renderShortcutEditor();
  renderFunctionKeyBar();
  saveHeldCarts(state.heldCarts);
}

function getKeyMap() {
  return { ...DEFAULT_SHORTCUTS, ...((state.settings && state.settings.shortcutKeys) || {}) };
}

function renderShortcutEditor() {
  const grid = $('shortcut-editor-grid');
  if (!grid) return;
  const map = getKeyMap();
  grid.innerHTML = FKEY_LIST.map((key) => {
    const selected = map[key] || DEFAULT_SHORTCUTS[key];
    const opts = SHORTCUT_ACTIONS.map((a) =>
      `<option value="${a.id}" ${a.id === selected ? 'selected' : ''}>${esc(a.settings)}</option>`
    ).join('');
    return `
      <div class="shortcut-item">
        <span class="shortcut-keycap">${key}</span>
        <select data-fkey="${key}">${opts}</select>
      </div>`;
  }).join('');
}

function readShortcutEditorValues() {
  const map = {};
  FKEY_LIST.forEach((key) => {
    const el = document.querySelector(`#shortcut-editor-grid select[data-fkey="${key}"]`);
    map[key] = el ? el.value : DEFAULT_SHORTCUTS[key];
  });
  return map;
}

function renderFunctionKeyBar() {
  const bar = $('fkey-bar');
  if (!bar) return;
  const show = state.user && (state.activeTab === 'pos' || state.activeTab === 'desk');
  bar.classList.toggle('hidden', !show);
  if (!show) return;

  const map = getKeyMap();
  const isDesk = state.activeTab === 'desk';
  bar.innerHTML = FKEY_LIST.map((key) => {
    const actionId = map[key] || 'Disabled';
    const meta = SHORTCUT_ACTIONS.find((a) => a.id === actionId) || SHORTCUT_ACTIONS[SHORTCUT_ACTIONS.length - 1];
    const label = isDesk ? meta.desk : meta.pos;
    return `
      <button type="button" class="fkey-btn ${meta.cls}" data-action="${actionId}" title="${key}: ${esc(meta.settings)}">
        <span class="fkey-cap">${key}</span>
        <span class="fkey-lbl">${esc(label)}</span>
      </button>`;
  }).join('');
}

$('fkey-bar').addEventListener('click', (e) => {
  const btn = e.target.closest('.fkey-btn');
  if (!btn) return;
  executeShortcutAction(btn.dataset.action);
});

window.addEventListener('keydown', (e) => {
  if (!state.user || (state.activeTab !== 'pos' && state.activeTab !== 'desk')) return;
  if (/^F([1-9]|1[0-2])$/.test(e.key)) {
    e.preventDefault();
    e.stopPropagation();
    const actionId = getKeyMap()[e.key];
    executeShortcutAction(actionId);
    return;
  }

  const tag = (document.activeElement && document.activeElement.tagName) || '';
  const inInput = ['INPUT', 'SELECT', 'TEXTAREA'].includes(tag);

  if (e.key === 'Escape') {
    if (inInput) document.activeElement.blur();
    if (state.activeTab === 'pos') {
      const bc = $('pos-barcode');
      if (bc) { bc.focus(); bc.select(); }
    }
    return;
  }

  if ((e.key === 'ArrowUp' || e.key === 'ArrowDown') && !inInput) {
    const dir = e.key === 'ArrowDown' ? 1 : -1;
    if (state.activeTab === 'pos' && state.cart.length > 0) {
      e.preventDefault();
      let idx = state.selectedCartIndex;
      if (idx < 0) idx = 0;
      else idx = Math.max(0, Math.min(state.cart.length - 1, idx + dir));
      state.selectedCartIndex = idx;
      renderCart();
    } else if (state.activeTab === 'desk') {
      const rows = getFilteredDeskOrders();
      if (rows.length === 0) return;
      e.preventDefault();
      const curIdx = rows.findIndex((o) => o.id === state.selectedOrder?.id);
      const nextIdx = curIdx < 0 ? 0 : Math.max(0, Math.min(rows.length - 1, curIdx + dir));
      selectDeskOrder(rows[nextIdx].id);
    }
  }
}, true);

function getActiveCartIndex() {
  if (state.cart.length === 0) return -1;
  if (state.selectedCartIndex >= 0 && state.selectedCartIndex < state.cart.length) return state.selectedCartIndex;
  return state.cart.length - 1;
}

async function executeShortcutAction(actionId) {
  if (!actionId || actionId === 'Disabled') return;
  const isDesk = state.activeTab === 'desk';

  if (isDesk) {
    switch (actionId) {
      case 'FocusBarcode': {
        await loadDeskQueue(false);
        const rows = getFilteredDeskOrders();
        if (rows.length > 0 && !state.selectedOrder) await selectDeskOrder(rows[0].id);
        break;
      }
      case 'FocusSearch': {
        const pills = Array.from(document.querySelectorAll('#desk-filters .filter-pill'));
        const cur = pills.findIndex((p) => p.classList.contains('active'));
        const next = pills[(cur + 1) % pills.length];
        if (next) next.click();
        break;
      }
      case 'ChangeQty':
      case 'FocusPatientRx': {
        const si = $('desk-manual-si');
        if (si && !si.closest('.hidden') && !si.disabled) { si.focus(); si.select(); }
        else toast('Manual SI# is only used in Core Mode.', 'ok');
        break;
      }
      case 'ToggleUnit': {
        const pm = $('desk-pay-method');
        if (pm && !pm.disabled) pm.focus();
        break;
      }
      case 'CycleDiscount': {
        const pm = $('desk-pay-method');
        if (!pm || pm.disabled) break;
        const methods = ['Cash', 'Card', 'EWallet'];
        pm.value = methods[(methods.indexOf(pm.value) + 1) % methods.length];
        pm.dispatchEvent(new Event('change'));
        toast(`Payment method: ${pm.value}`);
        break;
      }
      case 'HoldCart': {
        const btn = document.querySelector('#desk-filters .filter-pill[data-filter="unpaid"]');
        if (btn) btn.click();
        break;
      }
      case 'RecallCart': {
        const btn = document.querySelector('#desk-filters .filter-pill[data-filter="active"]');
        if (btn) btn.click();
        break;
      }
      case 'RemoveCartItem':
      case 'VoidOrder': {
        if (state.user.role === 'Admin' && state.selectedOrder && state.selectedOrder.orderStatus !== 'Voided') {
          $('desk-void-btn').click();
        }
        break;
      }
      case 'ClearCart':
      case 'CallQueue': {
        if (state.selectedOrder && state.selectedOrder.orderStatus !== 'Voided') {
          $('desk-call-btn').click();
        }
        break;
      }
      case 'TenderCash': {
        if (!state.selectedOrder || state.selectedOrder.orderStatus === 'Voided' || state.user.role !== 'Admin') break;
        $('desk-pay-method').value = 'Cash';
        updateDeskChangeDisplay();
        const t = $('desk-tendered');
        t.focus(); t.select();
        break;
      }
      case 'TenderNonCash': {
        if (!state.selectedOrder || state.selectedOrder.orderStatus === 'Voided' || state.user.role !== 'Admin') break;
        const pm = $('desk-pay-method');
        pm.value = pm.value === 'Card' ? 'EWallet' : 'Card';
        pm.dispatchEvent(new Event('change'));
        toast(`Payment set to ${pm.value}`);
        break;
      }
      case 'MarkCompleted': {
        if (state.selectedOrder && state.selectedOrder.paymentStatus === 'Paid' && state.selectedOrder.orderStatus !== 'Completed') {
          $('desk-complete-btn').click();
        } else {
          toast('Accept payment before marking completed.', 'err');
        }
        break;
      }
      case 'SubmitOrComplete': {
        if (!state.selectedOrder || state.selectedOrder.orderStatus === 'Voided' || state.user.role !== 'Admin') break;
        const method = $('desk-pay-method').value;
        const total = Number(state.selectedOrder.totalAmount || 0);
        const tendered = method === 'Cash' ? parseFloat($('desk-tendered').value || '0') : total;
        if (method === 'Cash' && tendered < total) {
          toast('Enter sufficient cash amount before completing.', 'err');
          const t = $('desk-tendered');
          t.focus(); t.select();
          break;
        }
        $('desk-accept-complete-btn').click();
        break;
      }
    }
    return;
  }

  // Cashier POS actions
  switch (actionId) {
    case 'FocusBarcode': {
      const bc = $('pos-barcode');
      bc.focus(); bc.select();
      break;
    }
    case 'FocusSearch': {
      const s = $('pos-search');
      s.focus(); s.select();
      break;
    }
    case 'ChangeQty': {
      const idx = getActiveCartIndex();
      if (idx < 0) { toast('Cart is empty.', 'err'); break; }
      const item = state.cart[idx];
      const input = prompt(`Enter quantity for ${item.name}:`, String(item.quantity));
      if (input === null) break;
      const qty = parseInt(input, 10);
      if (Number.isNaN(qty) || qty <= 0) { toast('Enter a positive whole number.', 'err'); break; }
      state.cart[idx].quantity = qty;
      state.selectedCartIndex = idx;
      await renderCart();
      break;
    }
    case 'ToggleUnit': {
      const idx = getActiveCartIndex();
      if (idx < 0) { toast('Cart is empty.', 'err'); break; }
      state.cart[idx].isPackUnit = !state.cart[idx].isPackUnit;
      state.selectedCartIndex = idx;
      await renderCart();
      toast(`Unit: ${state.cart[idx].isPackUnit ? state.cart[idx].packUnit : state.cart[idx].baseUnit}`);
      break;
    }
    case 'CycleDiscount': {
      const sel = $('pos-discount-type');
      const opts = Array.from(sel.options).map((o) => o.value);
      sel.value = opts[(opts.indexOf(sel.value) + 1) % opts.length];
      await refreshTaxPreview();
      toast(`Discount: ${sel.value}`);
      if (['SeniorCitizen','PWD','SoloParent','NAAC'].includes(sel.value)) {
        $('pos-discount-id').focus();
      }
      break;
    }
    case 'HoldCart': {
      if (state.cart.length === 0) { toast('Nothing in cart to hold.', 'err'); break; }
      const snapshot = {
        cart: state.cart,
        discountType: $('pos-discount-type').value,
        promoDiscountAmount: $('pos-promo-amount').value,
        discountIdNumber: $('pos-discount-id').value,
        discountHolderName: $('pos-discount-holder').value,
        patientName: $('pos-patient').value,
        doctorName: $('pos-doctor').value,
        doctorLicense: $('pos-doctor-lic').value,
        heldAt: new Date().toLocaleTimeString('en-PH')
      };
      saveHeldCarts([...state.heldCarts, snapshot]);
      state.cart = [];
      state.selectedCartIndex = -1;
      $('pos-discount-type').value = 'None';
      $('pos-promo-amount').value = '0';
      $('pos-discount-id').value = '';
      $('pos-discount-holder').value = '';
      $('pos-patient').value = '';
      $('pos-doctor').value = '';
      $('pos-doctor-lic').value = '';
      await renderCart();
      toast(`Order held (${state.heldCarts.length} waiting). Press F7 to recall.`);
      break;
    }
    case 'RecallCart': {
      if (state.heldCarts.length === 0) { toast('No held orders to recall.', 'err'); break; }
      if (state.cart.length > 0 && !confirm('Replace current cart with the last held order?')) break;
      const list = [...state.heldCarts];
      const snap = list.pop();
      saveHeldCarts(list);
      state.cart = snap.cart || [];
      state.selectedCartIndex = state.cart.length - 1;
      $('pos-discount-type').value = snap.discountType || 'None';
      $('pos-promo-amount').value = snap.promoDiscountAmount || '0';
      $('pos-discount-id').value = snap.discountIdNumber || '';
      $('pos-discount-holder').value = snap.discountHolderName || '';
      $('pos-patient').value = snap.patientName || '';
      $('pos-doctor').value = snap.doctorName || '';
      $('pos-doctor-lic').value = snap.doctorLicense || '';
      await renderCart();
      toast(`Recalled order held at ${snap.heldAt}.`);
      break;
    }
    case 'RemoveCartItem':
    case 'VoidOrder': {
      const idx = getActiveCartIndex();
      if (idx < 0) { toast('Cart is empty.', 'err'); break; }
      const removed = state.cart.splice(idx, 1)[0];
      state.selectedCartIndex = Math.min(idx, state.cart.length - 1);
      await renderCart();
      toast(`Removed ${removed.name}.`);
      break;
    }
    case 'FocusPatientRx': {
      $('pos-patient').focus();
      break;
    }
    case 'ClearCart': {
      if (state.cart.length > 0 && !confirm('Clear current order cart and start a new order?')) break;
      state.cart = [];
      state.selectedCartIndex = -1;
      $('pos-discount-type').value = 'None';
      $('pos-patient').value = '';
      $('pos-doctor').value = '';
      $('pos-doctor-lic').value = '';
      await renderCart();
      $('pos-barcode').focus();
      toast('Cart cleared.');
      break;
    }
    case 'TenderCash':
    case 'TenderNonCash': {
      toast('Payment is handled at the Admin Desk. Press F12 to send order to queue.');
      $('pos-checkout-btn').focus();
      break;
    }
    case 'CallQueue': {
      toast('Queue calling is available on the Admin Desk.');
      break;
    }
    case 'SubmitOrComplete':
    case 'MarkCompleted': {
      $('pos-checkout-btn').click();
      break;
    }
  }
}

// -------- Auth handlers --------
$('setup-btn').addEventListener('click', async () => {
  const errEl = $('setup-error');
  errEl.classList.add('hidden');
  const pw = $('setup-pass').value;
  const cf = $('setup-confirm').value;
  if (pw.length < 12) { errEl.textContent = 'Password must be at least 12 characters.'; errEl.classList.remove('hidden'); return; }
  if (pw !== cf) { errEl.textContent = 'Passwords do not match.'; errEl.classList.remove('hidden'); return; }
  try {
    await api('/api/setup', { method: 'POST', body: JSON.stringify({ adminPassword: pw }) });
    toast('Database initialized! Please sign in as admin.');
    showLogin();
  } catch (e) {
    errEl.textContent = e.message;
    errEl.classList.remove('hidden');
  }
});

$('login-btn').addEventListener('click', async () => {
  const errEl = $('login-error');
  errEl.classList.add('hidden');
  try {
    state.user = await api('/api/auth/login', {
      method: 'POST',
      body: JSON.stringify({ username: $('login-user').value, password: $('login-pass').value })
    });
    $('login-pass').value = '';
    await enterApp();
  } catch (e) {
    errEl.textContent = e.message;
    errEl.classList.remove('hidden');
  }
});

$('login-pass').addEventListener('keydown', (e) => { if (e.key === 'Enter') $('login-btn').click(); });

$('logout-btn').addEventListener('click', async () => {
  stopDeskPolling();
  await api('/api/auth/logout', { method: 'POST' });
  state.user = null;
  state.cart = [];
  state.selectedOrder = null;
  showLogin();
});

// -------- Tabs --------
$('nav-tabs').addEventListener('click', async (e) => {
  const btn = e.target.closest('.nav-tab');
  if (!btn) return;
  await switchTab(btn.dataset.tab);
});

// -------- UNIFIED ADMIN DESK --------
$('desk-filters').addEventListener('click', async (e) => {
  const btn = e.target.closest('.filter-pill');
  if (!btn) return;
  state.deskFilter = btn.dataset.filter;
  document.querySelectorAll('.filter-pill').forEach((p) => p.classList.toggle('active', p === btn));
  renderDeskQueue();
});

$('desk-refresh-btn').addEventListener('click', () => loadDeskQueue(false));

async function loadDeskQueue(silent = false) {
  try {
    state.deskOrders = await api('/api/orders?limit=150');
    renderDeskQueue();
    if (state.selectedOrder && !silent) {
      const stillExists = state.deskOrders.some((o) => o.id === state.selectedOrder.id);
      if (stillExists) {
        await selectDeskOrder(state.selectedOrder.id, true);
      }
    }
  } catch (e) {
    if (!silent) toast(e.message, 'err');
  }
}

function getFilteredDeskOrders() {
  const f = state.deskFilter;
  if (f === 'active') return state.deskOrders.filter((o) => o.orderStatus === 'Pending' || o.orderStatus === 'ReadyForPickup');
  if (f === 'unpaid') return state.deskOrders.filter((o) => o.paymentStatus === 'Unpaid' && o.orderStatus !== 'Voided');
  if (f === 'all') return state.deskOrders;
  return state.deskOrders.filter((o) => o.orderStatus === f);
}

function renderDeskQueue() {
  const rows = getFilteredDeskOrders();
  const selId = state.selectedOrder?.id;
  $('desk-queue-body').innerHTML = rows.length === 0
    ? '<tr><td colspan="6" style="text-align:center;color:#64748b;padding:24px;">No orders in this filter.</td></tr>'
    : rows.map((o) => `
      <tr class="queue-row ${o.id === selId ? 'selected' : ''}" onclick="selectDeskOrder(${o.id})">
        <td><strong>#${o.queueNumber}</strong></td>
        <td>${esc(o.invoiceNumber)}${o.manualInvoiceNumber ? `<br><small style="color:#64748b">SI: ${esc(o.manualInvoiceNumber)}</small>` : ''}</td>
        <td>${esc(o.cashierUsername)}</td>
        <td class="num"><strong>${money(o.totalAmount)}</strong></td>
        <td><span class="badge ${o.paymentStatus === 'Paid' ? 'badge-paid' : 'badge-unpaid'}">${esc(o.paymentStatus)}</span></td>
        <td><span class="badge ${o.orderStatus === 'Voided' ? 'badge-danger' : o.orderStatus === 'Completed' ? 'badge-bir' : o.orderStatus === 'ReadyForPickup' ? 'badge-info' : 'badge-core'}">${esc(o.orderStatus)}</span></td>
      </tr>`).join('');
}

window.selectDeskOrder = async (orderId, preserveInput = false) => {
  try {
    const order = await api(`/api/orders/${orderId}`);
    state.selectedOrder = order;
    renderDeskQueue();
    renderDeskDetail(order, preserveInput);
  } catch (e) {
    toast(e.message, 'err');
  }
};

function renderDeskDetail(order, preserveInput = false) {
  $('desk-empty-state').classList.add('hidden');
  $('desk-detail-content').classList.remove('hidden');

  const isAdmin = state.user.role === 'Admin';
  const isVoided = order.orderStatus === 'Voided';
  const isPaid = order.paymentStatus === 'Paid';
  const birEnabled = !!(state.settings && state.settings.birPosModeEnabled);

  $('desk-q-num').textContent = `#${order.queueNumber}`;
  $('desk-inv-num').textContent = order.invoiceNumber + (order.manualInvoiceNumber ? `  •  Manual SI: ${order.manualInvoiceNumber}` : '');
  $('desk-meta').textContent = `By ${order.cashierUsername}  •  ${order.createdAt.slice(0, 19).replace('T', ' ')}`;

  const payBadge = $('desk-pay-badge');
  payBadge.textContent = order.paymentStatus.toUpperCase();
  payBadge.className = `badge ${isPaid ? 'badge-paid' : 'badge-unpaid'}`;

  const stBadge = $('desk-status-badge');
  stBadge.textContent = order.orderStatus;
  stBadge.className = `badge ${isVoided ? 'badge-danger' : order.orderStatus === 'Completed' ? 'badge-bir' : order.orderStatus === 'ReadyForPickup' ? 'badge-info' : 'badge-core'}`;

  const pParts = [];
  if (order.patientName) pParts.push(`Patient: <strong>${esc(order.patientName)}</strong>`);
  if (order.doctorName) pParts.push(`Rx Dr.: ${esc(order.doctorName)}${order.doctorLicense ? ` (${esc(order.doctorLicense)})` : ''}`);
  if (order.discountIdNumber) pParts.push(`ID: ${esc(order.discountIdNumber)} ${esc(order.discountHolderName || '')}`);
  $('desk-patient-meta').innerHTML = pParts.join(' &nbsp;•&nbsp; ');

  $('desk-items-body').innerHTML = order.items.map((it) => `
    <tr>
      <td><strong>${esc(it.medicineName)}</strong> ${esc(it.strength)}</td>
      <td>${esc(it.batchNumber)}<br><small style="color:#64748b">Exp: ${esc(it.expiryDate)}</small></td>
      <td class="num">${it.quantityInBaseUnits} ${esc(it.baseUnit)}</td>
      <td class="num">${money(it.unitPrice)}</td>
      <td class="num">${money(it.subtotal)}</td>
    </tr>`).join('');

  $('desk-gross').textContent = money(order.subtotalAmount);
  $('desk-disc-label').textContent = order.discountType;
  $('desk-disc').textContent = money(order.discountAmount);
  $('desk-vatable').textContent = money(order.vatableSales);
  $('desk-vatex').textContent = money(order.vatExemptSales);
  $('desk-vat').textContent = money(order.vatAmount);
  $('desk-total').textContent = money(order.totalAmount);

  const voidBanner = $('desk-voided-banner');
  if (isVoided) {
    voidBanner.textContent = `ORDER VOIDED — Stock restored to FEFO batches. Reason: ${order.voidReason || 'Not specified'}`;
    voidBanner.classList.remove('hidden');
  } else {
    voidBanner.classList.add('hidden');
  }

  $('desk-tender-panel').classList.toggle('hidden', isVoided);
  if (!isVoided) {
    const paidInfo = $('desk-paid-info');
    if (isPaid) {
      paidInfo.textContent = `Currently Paid: ${order.paymentMethod} ${money(order.amountTendered)}  |  Change Given: ${money(order.changeGiven)}. Enter a new bill amount below to perform a Change of Bills.`;
      paidInfo.classList.remove('hidden');
    } else {
      paidInfo.classList.add('hidden');
    }

    if (!preserveInput) {
      $('desk-pay-method').value = order.paymentMethod || 'Cash';
      $('desk-manual-si').value = order.manualInvoiceNumber || '';
      $('desk-tendered').value = isPaid ? order.amountTendered : order.totalAmount;
    }

    $('desk-accept-btn').textContent = isPaid ? 'Update Tender / Change Bills' : 'Accept Payment';
    $('desk-accept-btn').classList.toggle('hidden', !isAdmin);
    $('desk-accept-complete-btn').textContent = isPaid ? 'Update Bills & Complete' : 'Accept & Complete';
    $('desk-accept-complete-btn').classList.toggle('hidden', !isAdmin);
    $('desk-void-btn').classList.toggle('hidden', !isAdmin);
    $('desk-complete-btn').disabled = !isPaid || order.orderStatus === 'Completed';
    $('desk-pay-method').disabled = !isAdmin;
    $('desk-tendered').disabled = !isAdmin;
    $('desk-manual-si').disabled = !isAdmin;
    $('desk-quick-bills').classList.toggle('hidden', !isAdmin);

    updateDeskChangeDisplay();
  }

  $('desk-print-si-btn').classList.toggle('hidden', !birEnabled || isVoided);
  $('desk-print-si-btn').textContent = order.reprintCount > 0 ? 'Reprint BIR SI' : 'Print BIR SI';
}

function updateDeskChangeDisplay() {
  const order = state.selectedOrder;
  if (!order) return;
  const method = $('desk-pay-method').value;
  const total = Number(order.totalAmount || 0);
  const tendered = method === 'Cash' ? parseFloat($('desk-tendered').value || '0') : total;
  const diff = tendered - total;
  const box = $('desk-change-box');
  if (method === 'Cash' && diff < -0.001) {
    box.classList.add('short');
    $('desk-change-label').textContent = 'Short / Balance Due';
    $('desk-change-val').textContent = money(Math.abs(diff));
  } else {
    box.classList.remove('short');
    $('desk-change-label').textContent = 'Change Due';
    $('desk-change-val').textContent = money(Math.max(0, diff));
  }
}

$('desk-pay-method').addEventListener('change', () => {
  const order = state.selectedOrder;
  if (order && $('desk-pay-method').value !== 'Cash') {
    $('desk-tendered').value = order.totalAmount;
  }
  updateDeskChangeDisplay();
});
$('desk-tendered').addEventListener('input', updateDeskChangeDisplay);

$('desk-quick-bills').addEventListener('click', (e) => {
  const btn = e.target.closest('.bill-btn');
  if (!btn || !state.selectedOrder) return;
  const bill = btn.dataset.bill;
  $('desk-pay-method').value = 'Cash';
  if (bill === 'exact') {
    $('desk-tendered').value = Number(state.selectedOrder.totalAmount).toFixed(2);
  } else if (bill === 'clear') {
    $('desk-tendered').value = '0';
  } else {
    const current = parseFloat($('desk-tendered').value || '0');
    $('desk-tendered').value = (current + parseFloat(bill)).toFixed(2);
  }
  updateDeskChangeDisplay();
});

async function submitDeskTender(completeImmediately) {
  const order = state.selectedOrder;
  if (!order) return;
  try {
    const updated = await api(`/api/orders/${order.id}/tender`, {
      method: 'POST',
      body: JSON.stringify({
        paymentMethod: $('desk-pay-method').value,
        amountTendered: parseFloat($('desk-tendered').value || '0'),
        manualInvoiceNumber: $('desk-manual-si').value.trim(),
        completeImmediately
      })
    });
    state.selectedOrder = updated;
    toast(`Saved ${updated.invoiceNumber} — Change: ${money(updated.changeGiven)} (${updated.orderStatus})`);
    await loadDeskQueue(true);
    renderDeskDetail(updated);
    await loadRecentOrders();
  } catch (e) {
    toast(e.message, 'err');
  }
}

$('desk-accept-btn').addEventListener('click', () => submitDeskTender(false));
$('desk-accept-complete-btn').addEventListener('click', () => submitDeskTender(true));

$('desk-call-btn').addEventListener('click', async () => {
  if (!state.selectedOrder) return;
  try {
    const updated = await api(`/api/queue/${state.selectedOrder.id}/announce`, { method: 'POST' });
    state.selectedOrder = updated;
    toast(`Queue #${updated.queueNumber} called!`);
    await loadDeskQueue(true);
    renderDeskDetail(updated, true);
  } catch (e) { toast(e.message, 'err'); }
});

$('desk-complete-btn').addEventListener('click', async () => {
  if (!state.selectedOrder) return;
  try {
    const updated = await api(`/api/orders/${state.selectedOrder.id}/queue-status`, {
      method: 'POST',
      body: JSON.stringify({ status: 'Completed' })
    });
    state.selectedOrder = updated;
    toast(`Queue #${updated.queueNumber} marked Completed!`);
    await loadDeskQueue(true);
    renderDeskDetail(updated);
  } catch (e) { toast(e.message, 'err'); }
});

$('desk-void-btn').addEventListener('click', async () => {
  if (!state.selectedOrder) return;
  const reason = prompt(`Enter reason for voiding ${state.selectedOrder.invoiceNumber} (Queue #${state.selectedOrder.queueNumber}):`);
  if (!reason) return;
  try {
    const updated = await api(`/api/orders/${state.selectedOrder.id}/void`, {
      method: 'POST',
      body: JSON.stringify({ reason })
    });
    state.selectedOrder = updated;
    toast(`Order ${updated.invoiceNumber} voided and stock restored.`);
    await Promise.all([loadDeskQueue(true), searchPosMedicines(), loadRecentOrders()]);
    renderDeskDetail(updated);
  } catch (e) { toast(e.message, 'err'); }
});

$('desk-print-si-btn').addEventListener('click', async () => {
  if (!state.selectedOrder) return;
  try {
    const reprint = state.selectedOrder.reprintCount > 0;
    const r = await api(`/api/orders/${state.selectedOrder.id}/print-invoice?reprint=${reprint}`, { method: 'POST' });
    toast(r.message);
    await selectDeskOrder(state.selectedOrder.id, true);
  } catch (e) { toast(e.message, 'err'); }
});

$('desk-print-q-btn').addEventListener('click', async () => {
  if (!state.selectedOrder) return;
  try {
    const r = await api(`/api/orders/${state.selectedOrder.id}/print-queue`, { method: 'POST' });
    toast(r.message);
  } catch (e) { toast(e.message, 'err'); }
});

// -------- POS (ORDER ENTRY -> ADMIN QUEUE) --------
async function searchPosMedicines() {
  const q = $('pos-search').value.trim();
  const meds = await api(`/api/medicines?q=${encodeURIComponent(q)}`);
  state.medicines = meds;
  $('pos-med-results').innerHTML = meds.length === 0
    ? '<tr><td colspan="6" style="text-align:center;color:#64748b;">No medicines found.</td></tr>'
    : meds.map((m) => `
      <tr>
        <td><strong>${esc(m.genericName)}</strong> ${esc(m.strength)}<br><small style="color:#64748b">${esc(m.brandName)} ${m.isVatExempt ? '• VAT-Ex' : ''} ${m.isPrescriptionRequired ? '• Rx' : ''}</small></td>
        <td>${esc(m.barcode || '-')}</td>
        <td class="num">${money(m.sellingPricePerBaseUnit)}</td>
        <td class="num">${m.availableStock} ${esc(m.baseUnit)}</td>
        <td>${esc(m.earliestExpiry || '-')}</td>
        <td><button class="btn btn-sm" onclick="addToCart(${m.id})">Add</button></td>
      </tr>`).join('');
}

$('pos-search-btn').addEventListener('click', searchPosMedicines);
$('pos-search').addEventListener('keydown', (e) => { if (e.key === 'Enter') searchPosMedicines(); });

$('pos-barcode').addEventListener('keydown', async (e) => {
  if (e.key !== 'Enter') return;
  const code = $('pos-barcode').value.trim();
  if (!code) return;
  try {
    const med = await api(`/api/medicines/barcode/${encodeURIComponent(code)}`);
    addToCart(med.id, med);
    $('pos-barcode').value = '';
  } catch (err) {
    toast(err.message, 'err');
  }
});

window.addToCart = (medId, explicitMed) => {
  const med = explicitMed || state.medicines.find((m) => m.id === medId);
  if (!med) return;
  const existingIdx = state.cart.findIndex((c) => c.medicineId === med.id && !c.isPackUnit);
  if (existingIdx >= 0) {
    state.cart[existingIdx].quantity += 1;
    state.selectedCartIndex = existingIdx;
  } else {
    state.cart.push({ medicineId: med.id, name: `${med.genericName} ${med.strength}`, unitPrice: med.sellingPricePerBaseUnit, baseUnit: med.baseUnit, packUnit: med.packUnit, unitsPerPack: med.unitsPerPack, quantity: 1, isPackUnit: false });
    state.selectedCartIndex = state.cart.length - 1;
  }
  renderCart();
};

window.selectCartRow = (idx) => { state.selectedCartIndex = idx; renderCart(); };
window.removeCart = (idx) => {
  state.cart.splice(idx, 1);
  state.selectedCartIndex = Math.min(idx, state.cart.length - 1);
  renderCart();
};
window.updateCartQty = (idx, val) => { state.cart[idx].quantity = Math.max(1, parseInt(val || '1', 10)); renderCart(); };
window.updateCartUnit = (idx, val) => { state.cart[idx].isPackUnit = val === 'pack'; renderCart(); };

async function renderCart() {
  $('pos-cart-body').innerHTML = state.cart.length === 0
    ? '<tr><td colspan="5" style="text-align:center;color:#64748b;">Cart is empty</td></tr>'
    : state.cart.map((c, idx) => {
      const units = c.isPackUnit ? c.quantity * c.unitsPerPack : c.quantity;
      const lineTotal = units * c.unitPrice;
      return `
        <tr class="cart-row ${idx === state.selectedCartIndex ? 'selected' : ''}" onclick="selectCartRow(${idx})">
          <td>${esc(c.name)}</td>
          <td><input type="number" min="1" value="${c.quantity}" style="width:62px;" onclick="event.stopPropagation()" onchange="updateCartQty(${idx}, this.value)" /></td>
          <td>
            <select style="width:auto;" onclick="event.stopPropagation()" onchange="updateCartUnit(${idx}, this.value)">
              <option value="base" ${!c.isPackUnit ? 'selected' : ''}>${esc(c.baseUnit)}</option>
              <option value="pack" ${c.isPackUnit ? 'selected' : ''}>${esc(c.packUnit)} (x${c.unitsPerPack})</option>
            </select>
          </td>
          <td class="num">${money(lineTotal)}</td>
          <td><button class="btn btn-danger btn-sm" onclick="event.stopPropagation(); removeCart(${idx})">x</button></td>
        </tr>`;
    }).join('');
  await refreshTaxPreview();
}

function getCheckoutPayload() {
  return {
    items: state.cart.map((c) => ({ medicineId: c.medicineId, quantity: c.quantity, isPackUnit: c.isPackUnit })),
    discountType: $('pos-discount-type').value,
    promoDiscountAmount: parseFloat($('pos-promo-amount').value || '0'),
    discountIdNumber: $('pos-discount-id').value.trim(),
    discountHolderName: $('pos-discount-holder').value.trim(),
    patientName: $('pos-patient').value.trim(),
    doctorName: $('pos-doctor').value.trim(),
    doctorLicense: $('pos-doctor-lic').value.trim(),
    payImmediately: false
  };
}

async function refreshTaxPreview() {
  const dt = $('pos-discount-type').value;
  $('pos-promo-wrap').classList.toggle('hidden', dt !== 'Promo');
  $('pos-discount-id-wrap').classList.toggle('hidden', !['SeniorCitizen','PWD','SoloParent','NAAC'].includes(dt));
  const tax = await api('/api/orders/preview-tax', { method: 'POST', body: JSON.stringify(getCheckoutPayload()) });
  $('tot-gross').textContent = money(tax.grossSubtotal);
  $('tot-disc').textContent = money(tax.discountAmount);
  $('tot-vatable').textContent = money(tax.vatableSales);
  $('tot-vatex').textContent = money(tax.vatExemptSales);
  $('tot-vat').textContent = money(tax.vatAmount);
  $('tot-net').textContent = money(tax.netTotal);
}

['pos-discount-type','pos-promo-amount'].forEach((id) => $(id).addEventListener('change', refreshTaxPreview));

$('pos-checkout-btn').addEventListener('click', async () => {
  if (state.cart.length === 0) { toast('Add at least one medicine to cart.', 'err'); return; }
  try {
    const order = await api('/api/orders', { method: 'POST', body: JSON.stringify(getCheckoutPayload()) });
    const banner = $('pos-queue-confirm');
    banner.textContent = `Order sent to Admin Queue — Queue #${order.queueNumber} (${order.invoiceNumber})  •  Total Due: ${money(order.totalAmount)}`;
    banner.classList.remove('hidden');
    toast(`Sent Queue #${order.queueNumber} to Admin Desk!`);

    state.cart = [];
    $('pos-patient').value = '';
    $('pos-doctor').value = '';
    $('pos-doctor-lic').value = '';
    $('pos-discount-id').value = '';
    $('pos-discount-holder').value = '';
    await renderCart();
    await Promise.all([searchPosMedicines(), loadRecentOrders()]);
    if (state.user.role !== 'Cashier') {
      await loadDeskQueue(true);
    }
  } catch (e) {
    toast(e.message, 'err');
  }
});

async function loadRecentOrders() {
  const orders = await api('/api/orders?limit=25');
  $('pos-recent-orders').innerHTML = orders.map((o) => `
    <tr>
      <td><strong>#${o.queueNumber}</strong></td>
      <td>${esc(o.invoiceNumber)}</td>
      <td>${esc(o.discountType)}</td>
      <td class="num">${money(o.totalAmount)}</td>
      <td><span class="badge ${o.paymentStatus === 'Paid' ? 'badge-paid' : 'badge-unpaid'}">${esc(o.paymentStatus)}</span></td>
      <td><span class="badge ${o.orderStatus === 'Voided' ? 'badge-danger' : o.orderStatus === 'Completed' ? 'badge-bir' : o.orderStatus === 'ReadyForPickup' ? 'badge-info' : 'badge-core'}">${esc(o.orderStatus)}</span></td>
    </tr>`).join('');
}

// -------- Inventory --------
async function loadInventory() {
  const meds = await api('/api/medicines?includeInactive=true');
  $('grn-med-id').innerHTML = meds.map((m) => `<option value="${m.id}">${esc(m.genericName)} ${esc(m.strength)} (${esc(m.brandName)})</option>`).join('');
  $('inv-med-list').innerHTML = meds.map((m) => `
    <tr>
      <td>${m.id}</td>
      <td><strong>${esc(m.genericName)}</strong> ${esc(m.strength)}<br><small>${esc(m.brandName)}</small></td>
      <td>${esc(m.barcode || '-')}</td>
      <td>${esc(m.dosageForm)}</td>
      <td class="num">${money(m.sellingPricePerBaseUnit)}</td>
      <td class="num" style="color:${m.availableStock <= m.reorderLevelInBaseUnits ? '#b91c1c' : 'inherit'};font-weight:700;">${m.availableStock}</td>
      <td>${esc(m.earliestExpiry || '-')}</td>
      <td>${m.isVatExempt ? 'VAT-Ex ' : ''}${m.isPrescriptionRequired ? 'Rx' : 'OTC'}</td>
      <td><button class="btn btn-secondary btn-sm" onclick="viewBatches(${m.id})">View</button></td>
    </tr>`).join('');
  await loadExpiryAlerts();
}

async function loadExpiryAlerts() {
  const days = $('exp-horizon').value;
  const rows = await api(`/api/inventory/expiry-alerts?days=${days}`);
  $('inv-expiry-list').innerHTML = rows.length === 0
    ? '<tr><td colspan="5" style="text-align:center;color:#64748b;">No expiring batches in horizon.</td></tr>'
    : rows.map((r) => `
      <tr>
        <td>${esc(r.medicineName)}</td><td>${esc(r.batchNumber)}</td><td>${esc(r.expiryDate)}</td>
        <td class="num">${r.quantityRemaining}</td>
        <td class="num" style="color:${r.daysUntilExpiry <= 0 ? '#b91c1c' : '#b45309'};font-weight:700;">${r.daysUntilExpiry}</td>
      </tr>`).join('');
}

$('exp-horizon').addEventListener('change', loadExpiryAlerts);

window.viewBatches = async (medId) => {
  const batches = await api(`/api/medicines/${medId}/batches`);
  $('inv-batch-detail').innerHTML = batches.map((b) => `
    <tr><td>${b.id}</td><td>${esc(b.batchNumber)}</td><td>${esc(b.expiryDate)}</td><td class="num">${b.quantityRemaining}</td><td>${esc(b.status)}</td></tr>`).join('');
};

$('med-create-btn').addEventListener('click', async () => {
  try {
    await api('/api/medicines', {
      method: 'POST',
      body: JSON.stringify({
        barcode: $('med-barcode').value.trim() || null,
        genericName: $('med-generic').value.trim(),
        brandName: $('med-brand').value.trim(),
        strength: $('med-strength').value.trim(),
        dosageForm: $('med-dosage').value,
        baseUnit: $('med-base-unit').value.trim(),
        packUnit: $('med-pack-unit').value.trim(),
        unitsPerPack: parseInt($('med-units-pack').value || '1', 10),
        sellingPricePerBaseUnit: parseFloat($('med-price').value || '0'),
        reorderLevelInBaseUnits: parseInt($('med-reorder').value || '0', 10),
        isPrescriptionRequired: $('med-rx').checked,
        isVatExempt: $('med-vatex').checked,
        isActive: true
      })
    });
    toast('Medicine added.');
    $('med-barcode').value = ''; $('med-generic').value = ''; $('med-brand').value = ''; $('med-strength').value = '';
    await Promise.all([loadInventory(), searchPosMedicines()]);
  } catch (e) { toast(e.message, 'err'); }
});

$('grn-save-btn').addEventListener('click', async () => {
  try {
    await api('/api/inventory/receive', {
      method: 'POST',
      body: JSON.stringify({
        medicineId: parseInt($('grn-med-id').value, 10),
        grnNumber: $('grn-number').value.trim(),
        batchNumber: $('grn-batch').value.trim(),
        expiryDate: $('grn-expiry').value,
        shelfLocation: $('grn-shelf').value.trim(),
        packCount: parseInt($('grn-packs').value || '1', 10),
        unitsPerPack: parseInt($('grn-units').value || '1', 10),
        costPricePerBaseUnit: parseFloat($('grn-cost').value || '0')
      })
    });
    toast('Stock batch received.');
    await Promise.all([loadInventory(), searchPosMedicines()]);
  } catch (e) { toast(e.message, 'err'); }
});

$('q-btn').addEventListener('click', async () => {
  try {
    const r = await api('/api/inventory/quarantine', { method: 'POST', body: JSON.stringify({ batchNumber: $('q-batch').value.trim(), reason: $('q-reason').value.trim() }) });
    toast(r.message);
    await Promise.all([loadInventory(), searchPosMedicines()]);
  } catch (e) { toast(e.message, 'err'); }
});

// -------- Reports --------
async function loadReports() {
  const date = $('rep-date').value;
  const s = await api(`/api/reports/daily?date=${encodeURIComponent(date)}`);
  $('kpi-tx').textContent = s.completedCount;
  $('kpi-gross').textContent = money(s.grossSales);
  $('kpi-disc').textContent = money(s.discountTotal);
  $('kpi-net').textContent = money(s.netSales);

  if (state.user.role !== 'Cashier') {
    const discs = await api(`/api/reports/discounts?from=${encodeURIComponent(date)}&to=${encodeURIComponent(date)}`);
    $('rep-discount-body').innerHTML = discs.length === 0
      ? '<tr><td colspan="5" style="text-align:center;color:#64748b;">No discounted transactions.</td></tr>'
      : discs.map((d) => `<tr><td>${esc(d.invoiceNumber)}</td><td>${esc(d.manualInvoiceNumber || '-')}</td><td>${esc(d.discountType)}</td><td class="num">${money(d.discountAmount)}</td><td class="num">${money(d.totalAmount)}</td></tr>`).join('');
  }

  if (state.user.role === 'Admin') {
    const logs = await api('/api/reports/audit?limit=100');
    $('rep-audit-body').innerHTML = logs.map((l) => `<tr><td>${esc(l.createdAt.slice(11, 19))}</td><td>${esc(l.username)}</td><td>${esc(l.action)}</td><td>${esc(l.details)}</td></tr>`).join('');
  }
}

$('rep-load-btn').addEventListener('click', loadReports);

$('bir-xread-btn').addEventListener('click', async () => {
  try {
    const r = await api('/api/bir/readings', { method: 'POST', body: JSON.stringify({ readingType: 'XReading', date: $('rep-date').value, print: false }) });
    $('bir-reading-output').textContent = r.rawTextSnapshot;
    $('bir-reading-output').classList.remove('hidden');
    toast('X-Reading generated.');
  } catch (e) { toast(e.message, 'err'); }
});

$('bir-zread-btn').addEventListener('click', async () => {
  if (!confirm('Generate official End-of-Day Z-Reading? This is recorded permanently in the append-only audit log and e-Journal.')) return;
  try {
    const r = await api('/api/bir/readings', { method: 'POST', body: JSON.stringify({ readingType: 'ZReading', date: $('rep-date').value, print: false }) });
    $('bir-reading-output').textContent = r.rawTextSnapshot;
    $('bir-reading-output').classList.remove('hidden');
    toast('Z-Reading generated.');
  } catch (e) { toast(e.message, 'err'); }
});

$('bir-ejournal-btn').addEventListener('click', () => {
  window.location = `/api/bir/ejournal?date=${encodeURIComponent($('rep-date').value)}`;
});

// -------- Settings & Users --------
async function saveAllSettings(overrideShortcutKeys) {
  const enableBir = $('set-bir-enabled').checked;
  if (enableBir && !state.settings.birPosModeEnabled) {
    if (!confirm('WARNING: Only enable BIR POS Mode after BIR Accreditation and Final PTU have been issued. Continue?')) {
      $('set-bir-enabled').checked = false;
      return;
    }
  }
  try {
    state.settings = await api('/api/settings', {
      method: 'PUT',
      body: JSON.stringify({
        ...state.settings,
        storeName: $('set-store-name').value.trim(),
        storeAddress: $('set-store-addr').value.trim(),
        storeTin: $('set-store-tin').value.trim(),
        storeBranchCode: $('set-store-branch').value.trim(),
        storePhone: $('set-store-phone').value.trim(),
        vatRegistered: $('set-vat-reg').checked,
        vatRate: parseFloat($('set-vat-rate').value || '0.12'),
        printerTransport: $('set-printer-transport').value,
        printerTarget: $('set-printer-target').value.trim(),
        printerTcpPort: parseInt($('set-printer-port').value || '9100', 10),
        printerPaperWidthChars: parseInt($('set-printer-width').value || '48', 10),
        openCashDrawerOnPrint: $('set-drawer').checked,
        birPosModeEnabled: enableBir,
        birMinNumber: $('set-bir-min').value.trim(),
        birPtuNumber: $('set-bir-ptu').value.trim(),
        birPtuDateIssued: $('set-bir-ptu-date').value.trim(),
        birMachineSerial: $('set-bir-serial').value.trim(),
        birAccreditationNumber: $('set-bir-accred').value.trim(),
        birAccreditationDateIssued: $('set-bir-accred-date').value.trim(),
        birDeveloperName: $('set-bir-dev-name').value.trim(),
        birDeveloperTin: $('set-bir-dev-tin').value.trim(),
        birDeveloperAddress: $('set-bir-dev-addr').value.trim(),
        shortcutKeys: overrideShortcutKeys || readShortcutEditorValues()
      })
    });
    applyModeUi();
    renderShortcutEditor();
    renderFunctionKeyBar();
    if (state.selectedOrder) renderDeskDetail(state.selectedOrder, true);
    toast('Settings & shortcuts saved.');
  } catch (e) { toast(e.message, 'err'); }
}

$('set-save-btn').addEventListener('click', () => saveAllSettings());
$('set-save-keys-btn').addEventListener('click', () => saveAllSettings());
$('set-reset-keys-btn').addEventListener('click', () => {
  if (!confirm('Reset all F1–F12 shortcuts back to supermarket defaults?')) return;
  saveAllSettings({ ...DEFAULT_SHORTCUTS });
});

$('set-test-print-btn').addEventListener('click', async () => {
  try { const r = await api('/api/settings/test-print', { method: 'POST' }); toast(r.message); }
  catch (e) { toast(e.message, 'err'); }
});

$('set-backup-btn').addEventListener('click', async () => {
  try { const r = await api('/api/settings/backup', { method: 'POST' }); toast(`Backup saved: ${r.fileName}`); }
  catch (e) { toast(e.message, 'err'); }
});

async function loadUsers() {
  if (state.user.role !== 'Admin') return;
  const users = await api('/api/users');
  $('usr-list-body').innerHTML = users.map((u) => `
    <tr>
      <td>${u.id}</td><td>${esc(u.username)}</td><td>${esc(u.role)}</td>
      <td><span class="badge ${u.isActive ? 'badge-bir' : 'badge-danger'}">${u.isActive ? 'Active' : 'Disabled'}</span></td>
      <td>${u.username === 'admin' ? '-' : `<button class="btn btn-secondary btn-sm" onclick="toggleUser(${u.id}, ${!u.isActive})">${u.isActive ? 'Disable' : 'Enable'}</button>`}</td>
    </tr>`).join('');
}

$('usr-create-btn').addEventListener('click', async () => {
  try {
    await api('/api/users', { method: 'POST', body: JSON.stringify({ username: $('usr-name').value.trim(), password: $('usr-pass').value, role: $('usr-role').value }) });
    $('usr-name').value = ''; $('usr-pass').value = '';
    toast('User created.');
    await loadUsers();
  } catch (e) { toast(e.message, 'err'); }
});

window.toggleUser = async (id, isActive) => {
  try { await api(`/api/users/${id}/status`, { method: 'PUT', body: JSON.stringify({ isActive }) }); await loadUsers(); }
  catch (e) { toast(e.message, 'err'); }
};

boot();
