let queue = [];
let current = null;
let lastClassifiedId = null;
let currentBlobUrl = null;

function getToken() {
  const params = new URLSearchParams(window.location.search);
  const urlToken = params.get('token');
  if (urlToken) {
    localStorage.setItem('kouki.token', urlToken);
    return urlToken;
  }
  return localStorage.getItem('kouki.token') || '';
}

function setToken(token) {
  localStorage.setItem('kouki.token', token.trim());
}

async function apiFetch(path, options = {}) {
  const token = getToken();
  const headers = Object.assign({}, options.headers);
  if (token) {
    headers['Authorization'] = 'Bearer ' + token;
  }
  const separator = path.includes('?') ? '&' : '?';
  const urlWithToken = token ? `${path}${separator}token=${encodeURIComponent(token)}` : path;

  const res = await fetch(urlWithToken, Object.assign({}, options, { headers }));
  if (res.status === 401) {
    showAuthPrompt();
  }
  return res;
}

function showAuthPrompt() {
  const statsEl = document.getElementById('stats');
  if (statsEl) {
    statsEl.innerHTML = `
      <span style="color:var(--attention); font-weight:600;">Требуется токен:</span>
      <input type="password" id="input-token" placeholder="Bearer токен" style="padding:6px 10px; border-radius:var(--radius); border:1px solid var(--sand-deep); background:var(--tile); color:var(--ink); outline:none;" />
      <button type="button" id="btn-save-token" style="padding:6px 12px; background:var(--vermilion); color:#fff; border:none; border-radius:var(--radius); cursor:pointer; font-weight:600;">Войти</button>
    `;
    const btn = document.getElementById('btn-save-token');
    const inp = document.getElementById('input-token');
    if (btn && inp) {
      btn.onclick = () => {
        if (inp.value.trim()) {
          setToken(inp.value.trim());
          loadStats();
          fetchQueue();
        }
      };
      inp.onkeydown = (e) => {
        if (e.key === 'Enter' && inp.value.trim()) {
          setToken(inp.value.trim());
          loadStats();
          fetchQueue();
        }
      };
    }
  }
}

let isFetchingQueue = false;

async function loadStats() {
  try {
    const res = await apiFetch('/api/v1/telemetry/stats');
    if (res.ok) {
      const s = await res.json();
      const statsEl = document.getElementById('stats');
      if (statsEl) {
        const b = s.byLabel || {};
        const tp = b.TP || 0;
        const conf = b.CONFUSER || 0;
        const speech = b.SPEECH_NEG || 0;
        const noise = b.NOISE || 0;
        const processed = (s.labeledCount || 0) + (s.discardedCount || 0);
        const total = s.totalSamples || 0;
        const pct = total > 0 ? ((processed / total) * 100).toFixed(1) : '0.0';
        statsEl.innerHTML =
          `Очередь: <span>${s.reviewQueueCount}</span> | Не-речь (auto): <span>${s.autoNoiseCount}</span> | Размечено: <span>${s.labeledCount}</span> <span style="color:var(--ink-subtle); font-size:12px;">(TP: ${tp}, Conf: ${conf}, Speech: ${speech}, Noise: ${noise})</span> | Отброшено: <span>${s.discardedCount}</span> | Всего: <span>${total}</span> <span style="color:var(--accent); font-size:12px;">(обработано: ${processed}/${total}, ${pct}%)</span>`;
      }
    } else {
      const statsEl = document.getElementById('stats');
      if (statsEl) {
        statsEl.innerHTML = `<span style="color:var(--attention)">Ошибка загрузки статистики (${res.status}): проверьте права доступа или перезапустите сервис.</span>`;
      }
    }
  } catch (e) {
    console.error('Ошибка загрузки статистики', e);
  }
}

async function fetchQueue(andNext = true) {
  if (isFetchingQueue) return;
  isFetchingQueue = true;
  try {
    const res = await apiFetch('/api/v1/telemetry/review-queue?limit=50');
    if (res.ok) {
      const newItems = await res.json();
      const existingIds = new Set(queue.map(item => item.sampleId));
      for (const item of newItems) {
        if (!existingIds.has(item.sampleId) && (!current || current.sampleId !== item.sampleId)) {
          queue.push(item);
        }
      }
      if (andNext && !current && queue.length > 0) {
        nextSample();
      }
    } else {
      const contentEl = document.getElementById('content');
      if (contentEl && !current) {
        contentEl.innerHTML = `<div class="empty-state"><h3 style="color:var(--attention)">Ошибка загрузки очереди (${res.status})</h3><p>Сервер вернул статус ${res.status}. Проверьте доступность API.</p></div>`;
      }
    }
  } catch (e) {
    console.error('Ошибка загрузки очереди', e);
  } finally {
    isFetchingQueue = false;
  }
}

async function nextSample() {
  const contentEl = document.getElementById('content');
  if (queue.length <= 5) {
    fetchQueue(false);
  }
  if (queue.length === 0) {
    if (contentEl) {
      contentEl.innerHTML = '<div class="empty-state"><h3>Очередь аудита пуста!</h3><p>Все сэмплы проверены или ещё не поступили со станции.</p></div>';
    }
    current = null;
    return;
  }
  current = queue.shift();
  const setText = (id, val) => {
    const el = document.getElementById(id);
    if (el) el.textContent = val;
  };
  setText('m-id', current.sampleId);
  setText('m-station', current.stationId);
  setText('m-trigger', current.triggerType);
  setText('m-scores', `${current.l1Score.toFixed(2)} / ${current.l2Score.toFixed(2)}`);
  setText('m-thresholds', `${current.l1Threshold.toFixed(2)} / ${current.l2Threshold.toFixed(2)}`);
  setText('m-time', new Date(current.capturedAtUnixMs).toLocaleTimeString());

  const audio = document.getElementById('audio');
  if (audio) {
    try {
      const audioRes = await apiFetch(`/api/v1/telemetry/audio/${current.sampleId}`);
      if (audioRes.ok) {
        const blob = await audioRes.blob();
        if (currentBlobUrl) URL.revokeObjectURL(currentBlobUrl);
        currentBlobUrl = URL.createObjectURL(blob);
        audio.src = currentBlobUrl;
        audio.play().catch(() => {});
      }
    } catch (e) {
      console.error('Ошибка загрузки аудио', e);
    }
  }
}

async function classify(label) {
  if (!current) return;
  const sampleId = current.sampleId;
  lastClassifiedId = sampleId;
  try {
    await apiFetch(`/api/v1/telemetry/classify/${sampleId}`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ label })
    });
    loadStats();
    nextSample();
  } catch (e) {
    console.error('Ошибка отправки классификации', e);
  }
}

async function undo() {
  if (!lastClassifiedId) return;
  try {
    await apiFetch(`/api/v1/telemetry/undo/${lastClassifiedId}`, { method: 'POST' });
    lastClassifiedId = null;
    loadStats();
    fetchQueue();
  } catch (e) {
    console.error('Ошибка отмены', e);
  }
}

document.addEventListener('DOMContentLoaded', () => {
  document.addEventListener('click', (e) => {
    const btn = e.target.closest('button[data-action]');
    if (!btn) return;
    const action = btn.dataset.action;
    if (action === 'classify') {
      const label = btn.dataset.label;
      if (label) classify(label);
    } else if (action === 'undo') {
      undo();
    }
  });

  window.addEventListener('keydown', (e) => {
    if (e.target.tagName === 'INPUT' || e.target.tagName === 'TEXTAREA') return;
    if (e.code === 'Space') {
      e.preventDefault();
      const audio = document.getElementById('audio');
      if (audio) {
        if (audio.paused) audio.play(); else audio.pause();
      }
    } else if (e.key === '1') {
      classify('TP');
    } else if (e.key === '2') {
      classify('CONFUSER');
    } else if (e.key === '3') {
      classify('SPEECH_NEG');
    } else if (e.key === '4') {
      classify('NOISE');
    } else if (e.key === 'Delete' || e.key === 'Backspace') {
      classify('DISCARD');
    } else if (e.key === 'z' || e.key === 'Z' || e.key === 'я' || e.key === 'Я') {
      undo();
    }
  });

  loadStats();
  fetchQueue();
});
