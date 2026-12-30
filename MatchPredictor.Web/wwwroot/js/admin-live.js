(function () {
  const root = document.getElementById('mpLiveApp');
  if (!root) return;

  const stateUrl = root.dataset.stateUrl || '/Admin/Live?handler=State';
  const POLL_MS = 30000;
  let timerId = null;

  // Tab switching
  const tabs = Array.from(root.querySelectorAll('.mp-live-tab'));
  const panels = Array.from(root.querySelectorAll('.mp-live-panel'));

  function activateTab(tabName) {
    tabs.forEach((btn) => {
      const active = btn.dataset.tab === tabName;
      btn.classList.toggle('active', active);
      btn.setAttribute('aria-selected', active ? 'true' : 'false');
    });
    panels.forEach((panel) => {
      panel.classList.toggle('d-none', panel.dataset.panel !== tabName);
    });
  }

  tabs.forEach((btn) => {
    btn.addEventListener('click', () => activateTab(btn.dataset.tab));
  });

  function esc(str) {
    return String(str ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function formatMinute(track) {
    if (track.phase === 2) return 'HT';
    if (track.phase === 5) return 'FT';
    if (track.phase === 6) return 'VOID';
    if (track.phase === 0) return 'PRE';
    if (track.minute != null) {
      return track.stoppageMinute > 0 ? `${track.minute}+${track.stoppageMinute}'` : `${track.minute}'`;
    }
    return 'LIVE';
  }

  function statusKindClass(kind) {
    const names = ['pending', 'winning', 'losing', 'lockedwon', 'lockedlost', 'settledwon', 'settledlost', 'void'];
    return 'status-' + (names[kind] || 'pending');
  }

  function renderRedCards(count) {
    let html = '';
    for (let i = 0; i < (count || 0); i++) {
      html += '<span class="mp-live-redcard" title="Red card"></span>';
    }
    return html;
  }

  function renderTrackCards(tracks, isLiveSection) {
    if (!tracks || tracks.length === 0) {
      return `<div class="mp-empty-state"><h2>${isLiveSection ? 'No tracked matches currently in play' : 'No fixtures in this section'}</h2></div>`;
    }

    const cards = tracks.map((t) => {
      const badge = formatMinute(t);
      const phaseCss = t.phase === 2 ? 'is-ht' : (t.phase === 5 || t.phase === 6 || t.phase === 0 ? 'is-ft' : '');
      const scoreText = t.phase === 0
        ? 'vs'
        : (t.phase === 5 && t.finalRegularTimeScore ? esc(t.finalRegularTimeScore) : `${t.homeGoals} - ${t.awayGoals}`);

      const picksHtml = (t.picks || []).map((p) => {
        const probPill = p.liveModelProbability != null
          ? `<span class="mp-live-model-pill">${Math.round(p.liveModelProbability * 100)}% ${p.isModelPromoted ? 'model' : 'model · unproven'}</span>`
          : '';
        return `
          <div class="mp-live-pick-row ${statusKindClass(p.status?.kind)}">
            <div>
              <div><strong>${esc(p.predictedOutcome)}</strong> <small class="mp-sc-muted">(${esc(p.category)})</small></div>
              <div class="mp-live-pick-headline">${esc(p.status?.headline)}</div>
            </div>
            ${probPill}
          </div>`;
      }).join('');

      return `
        <article class="mp-live-card ${isLiveSection ? 'is-inplay' : ''}">
          <div class="mp-live-card-head">
            <span>${esc(t.league)}</span>
            <span class="mp-live-phase-pill ${phaseCss}">${esc(badge)}</span>
          </div>
          <div class="mp-live-scoreboard">
            <div class="mp-live-team">${esc(t.homeTeam)}${renderRedCards(t.homeRedCards)}</div>
            <div class="mp-live-score">${scoreText}</div>
            <div class="mp-live-team away">${esc(t.awayTeam)}${renderRedCards(t.awayRedCards)}</div>
          </div>
          <div class="mp-live-picks">${picksHtml}</div>
        </article>`;
    }).join('');

    return `<div class="mp-live-grid">${cards}</div>`;
  }

  async function refreshState() {
    const statusEl = document.getElementById('mpLivePollStatus');
    try {
      const resp = await fetch(stateUrl, { credentials: 'same-origin', headers: { Accept: 'application/json' } });
      if (!resp.ok) return;
      const data = await resp.json();

      const setCount = (id, n) => {
        const el = document.getElementById(id);
        if (el) el.textContent = String(n ?? 0);
      };

      setCount('mpCountLive', data.liveNow?.length);
      setCount('mpCountUpcoming', data.upcoming?.length);
      setCount('mpCountFinished', data.finishedToday?.length);
      setCount('mpCountShadow', data.recentShadowRecs?.length);
      setCount('mpCountPicks', data.visiblePicks?.length);

      const liveBox = document.getElementById('mpLiveNowContainer');
      if (liveBox) liveBox.innerHTML = renderTrackCards(data.liveNow, true);

      const upBox = document.getElementById('mpUpcomingContainer');
      if (upBox) upBox.innerHTML = renderTrackCards(data.upcoming, false);

      const finBox = document.getElementById('mpFinishedContainer');
      if (finBox) finBox.innerHTML = renderTrackCards(data.finishedToday, false);

      const staleBanner = document.getElementById('mpLiveStaleBanner');
      if (staleBanner) staleBanner.classList.toggle('d-none', !data.isFeedStale);

      if (statusEl) {
        const now = new Date();
        statusEl.textContent = `Updated ${now.toLocaleTimeString()} · 30s auto-refresh`;
      }
    } catch {
      if (statusEl) statusEl.textContent = 'Refresh error · retrying in 30s';
    }
  }

  function startPolling() {
    if (timerId !== null) return;
    timerId = window.setInterval(() => {
      if (document.visibilityState === 'visible') {
        refreshState();
      }
    }, POLL_MS);
  }

  function stopPolling() {
    if (timerId !== null) {
      window.clearInterval(timerId);
      timerId = null;
    }
  }

  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible') {
      refreshState();
      startPolling();
    } else {
      stopPolling();
    }
  });

  const manualBtn = document.getElementById('mpLiveManualRefresh');
  if (manualBtn) {
    manualBtn.addEventListener('click', () => refreshState());
  }

  if (document.visibilityState === 'visible') {
    startPolling();
  }
})();
