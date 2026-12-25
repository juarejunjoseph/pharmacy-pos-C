let voiceEnabled = false;
const announced = new Set();

function updateClock() {
  document.getElementById('clock').textContent = new Date().toLocaleTimeString('en-PH');
}
setInterval(updateClock, 1000);
updateClock();

document.getElementById('voice-toggle').addEventListener('click', (e) => {
  voiceEnabled = !voiceEnabled;
  e.target.textContent = voiceEnabled ? 'Voice Announcements: ON' : 'Enable Voice Announcements';
  if (voiceEnabled && 'speechSynthesis' in window) {
    speechSynthesis.speak(new SpeechSynthesisUtterance('Queue voice announcements enabled.'));
  }
});

function announce(queueNumber) {
  if (!voiceEnabled || !('speechSynthesis' in window)) return;
  const utter = new SpeechSynthesisUtterance(`Queue number ${queueNumber}, please proceed to the pharmacy counter.`);
  utter.rate = 0.92;
  speechSynthesis.speak(utter);
}

async function refreshBoard() {
  try {
    const h = await fetch('/api/health').then((r) => r.json());
    if (h.storeName) document.getElementById('store-title').textContent = `${h.storeName} — Queue Display`;

    const items = await fetch('/api/queue/board').then((r) => r.json());
    const ready = items.filter((x) => x.orderStatus === 'ReadyForPickup');
    const prep = items.filter((x) => x.orderStatus === 'Pending');

    const readyEl = document.getElementById('ready-list');
    readyEl.innerHTML = ready.length === 0
      ? '<div class="empty">Waiting for orders...</div>'
      : ready.map((x) => `<div class="ticket">#${x.queueNumber}</div>`).join('');

    const prepEl = document.getElementById('prep-list');
    prepEl.innerHTML = prep.length === 0
      ? '<div class="empty">No pending orders</div>'
      : prep.map((x) => `<div class="ticket">#${x.queueNumber}</div>`).join('');

    for (const r of ready) {
      if (!announced.has(r.orderId)) {
        announced.add(r.orderId);
        announce(r.queueNumber);
      }
    }
  } catch {
    // Silent retry on temporary network drop
  }
}

setInterval(refreshBoard, 3000);
refreshBoard();
