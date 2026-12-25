let state = {
  user: null,
  settings: null,
  medicines: [],
  cart: []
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
  $('setup-screen').classList.remove('hidden');
  $('login-screen').classList.add('hidden');
  $('app-shell').classList.add('hidden');
}

function showLogin() {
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
  $('header-user').textContent = `${state.user.username} (${state.user.role})`;
  $('tab-btn-settings').classList.toggle('hidden', state.user.role !== 'Admin');
  await loadSettings();
  await Promise.all([searchPosMedicines(), loadRecentOrders(), loadInventory(), loadQueue()]);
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
  $('pos-manual-inv-wrap').classList.toggle('hidden', bir);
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
  await api('/api/auth/logout', { method: 'POST' });
  state.user = null;
  state.cart = [];
  showLogin();
});

// -------- Tabs --------
$('nav-tabs').addEventListener('click', async (e) => {
  const btn = e.target.closest('.nav-tab');
  if (!btn) return;
  const tab = btn.dataset.tab;
  document.querySelectorAll('.nav-tab').forEach((b) => b.classList.toggle('active', b === btn));
  ['pos', 'inventory', 'queue', 'reports', 'settings'].forEach((t) => {
    $(`tab-${t}`).classList.toggle('hidden', t !== tab);
  });
  if (tab === 'inventory') await loadInventory();
  if (tab === 'queue') await loadQueue();
  if (tab === 'reports') await loadReports();
  if (tab === 'settings') { await loadSettings(); await loadUsers(); }
});

// -------- POS --------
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
  const existing = state.cart.find((c) => c.medicineId === med.id && !c.isPackUnit);
  if (existing) existing.quantity += 1;
  else state.cart.push({ medicineId: med.id, name: `${med.genericName} ${med.strength}`, unitPrice: med.sellingPricePerBaseUnit, baseUnit: med.baseUnit, packUnit: med.packUnit, unitsPerPack: med.unitsPerPack, quantity: 1, isPackUnit: false });
  renderCart();
};

window.removeCart = (idx) => { state.cart.splice(idx, 1); renderCart(); };
window.updateCartQty = (idx, val) => { state.cart[idx].quantity = Math.max(1, parseInt(val || '1', 10)); renderCart(); };
window.updateCartUnit = (idx, val) => { state.cart[idx].isPackUnit = val === 'pack'; renderCart(); };

async function renderCart() {
  $('pos-cart-body').innerHTML = state.cart.length === 0
    ? '<tr><td colspan="5" style="text-align:center;color:#64748b;">Cart is empty</td></tr>'
    : state.cart.map((c, idx) => {
      const units = c.isPackUnit ? c.quantity * c.unitsPerPack : c.quantity;
      const lineTotal = units * c.unitPrice;
      return `
        <tr>
          <td>${esc(c.name)}</td>
          <td><input type="number" min="1" value="${c.quantity}" style="width:62px;" onchange="updateCartQty(${idx}, this.value)" /></td>
          <td>
            <select style="width:auto;" onchange="updateCartUnit(${idx}, this.value)">
              <option value="base" ${!c.isPackUnit ? 'selected' : ''}>${esc(c.baseUnit)}</option>
              <option value="pack" ${c.isPackUnit ? 'selected' : ''}>${esc(c.packUnit)} (x${c.unitsPerPack})</option>
            </select>
          </td>
          <td class="num">${money(lineTotal)}</td>
          <td><button class="btn btn-danger btn-sm" onclick="removeCart(${idx})">x</button></td>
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
    manualInvoiceNumber: $('pos-manual-inv').value.trim(),
    paymentMethod: $('pos-pay-method').value,
    amountTendered: parseFloat($('pos-tendered').value || '0')
  };
}

async function refreshTaxPreview() {
  const dt = $('pos-discount-type').value;
  $('pos-promo-wrap').classList.toggle('hidden', dt !== 'Promo');
  $('pos-discount-id-wrap').classList.toggle('hidden', !['SeniorCitizen','PWD','SoloParent','NAAC'].includes(dt));
  const payload = getCheckoutPayload();
  const tax = await api('/api/orders/preview-tax', { method: 'POST', body: JSON.stringify(payload) });
  $('tot-gross').textContent = money(tax.grossSubtotal);
  $('tot-disc').textContent = money(tax.discountAmount);
  $('tot-vatable').textContent = money(tax.vatableSales);
  $('tot-vatex').textContent = money(tax.vatExemptSales);
  $('tot-vat').textContent = money(tax.vatAmount);
  $('tot-net').textContent = money(tax.netTotal);
  window.__lastNetTotal = tax.netTotal;
  updateChange();
}

function updateChange() {
  const net = window.__lastNetTotal || 0;
  const method = $('pos-pay-method').value;
  const tendered = method === 'Cash' ? parseFloat($('pos-tendered').value || '0') : net;
  $('pos-change').value = money(Math.max(0, tendered - net));
}

['pos-discount-type','pos-promo-amount','pos-pay-method'].forEach((id) => $(id).addEventListener('change', refreshTaxPreview));
$('pos-tendered').addEventListener('input', updateChange);

$('pos-checkout-btn').addEventListener('click', async () => {
  if (state.cart.length === 0) { toast('Add at least one medicine to cart.', 'err'); return; }
  try {
    const order = await api('/api/orders', { method: 'POST', body: JSON.stringify(getCheckoutPayload()) });
    toast(`Sale completed: ${order.invoiceNumber} (Queue #${order.queueNumber})`);
    state.cart = [];
    $('pos-manual-inv').value = '';
    $('pos-patient').value = '';
    $('pos-doctor').value = '';
    $('pos-doctor-lic').value = '';
    $('pos-tendered').value = '0';
    await renderCart();
    await Promise.all([searchPosMedicines(), loadRecentOrders(), loadQueue()]);
  } catch (e) {
    toast(e.message, 'err');
  }
});

async function loadRecentOrders() {
  const orders = await api('/api/orders?limit=25');
  const bir = state.settings && state.settings.birPosModeEnabled;
  $('pos-recent-orders').innerHTML = orders.map((o) => `
    <tr>
      <td><strong>${esc(o.invoiceNumber)}</strong></td>
      <td>${esc(o.manualInvoiceNumber || '-')}</td>
      <td>#${o.queueNumber}</td>
      <td>${esc(o.discountType)}</td>
      <td class="num">${money(o.totalAmount)}</td>
      <td><span class="badge ${o.orderStatus === 'Voided' ? 'badge-danger' : o.orderStatus === 'Completed' ? 'badge-bir' : 'badge-info'}">${esc(o.orderStatus)}</span></td>
      <td style="white-space:nowrap;">
        ${bir ? `<button class="btn btn-sm" onclick="printInvoice(${o.id}, ${o.reprintCount > 0})">${o.reprintCount > 0 ? 'Reprint SI' : 'Print SI'}</button>` : ''}
        <button class="btn btn-secondary btn-sm" onclick="printQueue(${o.id})">Q-Ticket</button>
        ${(o.orderStatus !== 'Voided' && state.user.role !== 'Cashier') ? `<button class="btn btn-danger btn-sm" onclick="voidOrder(${o.id})">Void</button>` : ''}
      </td>
    </tr>`).join('');
}

window.printInvoice = async (id, reprint) => {
  try {
    const r = await api(`/api/orders/${id}/print-invoice?reprint=${reprint}`, { method: 'POST' });
    toast(r.message);
    await loadRecentOrders();
  } catch (e) { toast(e.message, 'err'); }
};
window.printQueue = async (id) => {
  try { const r = await api(`/api/orders/${id}/print-queue`, { method: 'POST' }); toast(r.message); }
  catch (e) { toast(e.message, 'err'); }
};
window.voidOrder = async (id) => {
  const reason = prompt('Enter reason for voiding this order:');
  if (!reason) return;
  try {
    await api(`/api/orders/${id}/void`, { method: 'POST', body: JSON.stringify({ reason }) });
    toast('Order voided and stock restored.');
    await Promise.all([loadRecentOrders(), searchPosMedicines(), loadQueue()]);
  } catch (e) { toast(e.message, 'err'); }
};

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

// -------- Queue --------
async function loadQueue() {
  const orders = await api('/api/orders?limit=50');
  const active = orders.filter((o) => o.orderStatus !== 'Voided');
  $('queue-list-body').innerHTML = active.map((o) => `
    <tr>
      <td><strong>#${o.queueNumber}</strong></td>
      <td>${esc(o.invoiceNumber)}</td>
      <td>${esc(o.patientName || '-')}</td>
      <td class="num">${money(o.totalAmount)}</td>
      <td><span class="badge ${o.orderStatus === 'ReadyForPickup' ? 'badge-bir' : o.orderStatus === 'Completed' ? 'badge-info' : 'badge-core'}">${esc(o.orderStatus)}</span></td>
      <td style="white-space:nowrap;">
        <button class="btn btn-sm" onclick="announceQueue(${o.id})">Call / Ready</button>
        <button class="btn btn-secondary btn-sm" onclick="setQueueStatus(${o.id}, 'Completed')">Complete</button>
      </td>
    </tr>`).join('');
}

$('queue-refresh-btn').addEventListener('click', loadQueue);
window.announceQueue = async (id) => {
  try { await api(`/api/queue/${id}/announce`, { method: 'POST' }); toast('Queue number announced!'); await loadQueue(); }
  catch (e) { toast(e.message, 'err'); }
};
window.setQueueStatus = async (id, status) => {
  try { await api(`/api/orders/${id}/queue-status`, { method: 'POST', body: JSON.stringify({ status }) }); await loadQueue(); }
  catch (e) { toast(e.message, 'err'); }
};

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
$('set-save-btn').addEventListener('click', async () => {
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
        birDeveloperAddress: $('set-bir-dev-addr').value.trim()
      })
    });
    applyModeUi();
    await loadRecentOrders();
    toast('Settings saved.');
  } catch (e) { toast(e.message, 'err'); }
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
