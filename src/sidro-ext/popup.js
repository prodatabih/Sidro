const viewCapture = document.getElementById('view-capture');
const viewPair = document.getElementById('view-pair');
const btnSettings = document.getElementById('btn-settings');
const btnSend = document.getElementById('btn-send');
const chkPrivate = document.getElementById('chk-private');
const inputKey = document.getElementById('input-key');
const btnPair = document.getElementById('btn-pair');
const statusEl = document.getElementById('status');

function showStatus(msg, isError = false) {
  statusEl.textContent = msg;
  statusEl.className = `status ${isError ? 'err' : 'ok'}`;
}

function clearStatus() {
  statusEl.className = 'status';
  statusEl.textContent = '';
}

function showCaptureView() {
  viewPair.classList.add('hidden');
  viewCapture.classList.remove('hidden');
  btnSettings.classList.remove('hidden');
}

function showPairView() {
  viewCapture.classList.add('hidden');
  viewPair.classList.remove('hidden');
  btnSettings.classList.add('hidden');
  setTimeout(() => inputKey.focus(), 50);
}

async function init() {
  const { apiKey } = await chrome.storage.local.get(['apiKey']);
  if (apiKey) {
    showCaptureView();
  } else {
    showPairView();
  }
}

btnSettings.addEventListener('click', () => {
  clearStatus();
  showPairView();
});

btnPair.addEventListener('click', async () => {
  const key = inputKey.value.trim();
  if (!key) {
    showStatus('Zalijepi ključ iz Sidro → Postavke.', true);
    return;
  }

  btnPair.disabled = true;
  clearStatus();

  const check = await chrome.runtime.sendMessage({
    type: 'TEST_CONNECTION',
    apiKey: key
  });

  btnPair.disabled = false;

  if (!check?.ok) {
    if (check?.status === 0) {
      showStatus('Sidro ne odgovara na 127.0.0.1:5180. Provjeri da li radi Sidro.Tray.exe.', true);
    } else {
      showStatus('Ključ nije ispravan. Generiši novi u Sidro → Postavke.', true);
    }
    return;
  }

  await chrome.storage.local.set({ apiKey: key });
  inputKey.value = '';
  showCaptureView();
  showStatus('Povezano sa Sidrom!');
});

btnSend.addEventListener('click', async () => {
  btnSend.disabled = true;
  btnSend.textContent = 'Šaljem u Sidro…';
  clearStatus();

  const res = await chrome.runtime.sendMessage({
    type: 'CAPTURE_MAIL',
    isPrivate: chkPrivate.checked
  });

  btnSend.disabled = false;
  btnSend.textContent = 'Pošalji ovaj mail u Sidro';

  if (res?.needsPairing) {
    showPairView();
    showStatus(res.message, true);
    return;
  }

  if (res?.ok) {
    const label = res.title ? `${res.message} — ${res.title}` : res.message;
    showStatus(label, false);
  } else {
    showStatus(res?.message || 'Slanje nije uspjelo.', true);
  }
});

void init();
