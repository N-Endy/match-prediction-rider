(function () {
  'use strict';

  const HANDLE_STORAGE_KEY = 'mp_twitter_studio_handle_v1';

  const PALETTES = {
    DailySafe: {
      accent: '#10b981',
      accentSoft: 'rgba(16, 185, 129, 0.16)',
      accentBorder: 'rgba(16, 185, 129, 0.55)',
      tag: 'DAILY SAFE · ANCHOR SLIP'
    },
    SmartAcca: {
      accent: '#f59e0b',
      accentSoft: 'rgba(245, 158, 11, 0.16)',
      accentBorder: 'rgba(245, 158, 11, 0.55)',
      tag: 'SMART ACCA · CURATED MULTI'
    },
    ValueSingle: {
      accent: '#f97316',
      accentSoft: 'rgba(249, 115, 22, 0.16)',
      accentBorder: 'rgba(249, 115, 22, 0.55)',
      tag: 'VALUE SINGLE · PRICING EDGE'
    },
    Won: {
      accent: '#10b981',
      accentSoft: 'rgba(16, 185, 129, 0.22)',
      accentBorder: 'rgba(16, 185, 129, 0.78)',
      tag: 'GREEN TICKET · VERIFIED WIN'
    }
  };

  function normalizeHandle(raw) {
    const cleaned = (raw || '').trim();
    if (!cleaned) return '';
    return cleaned.startsWith('@') ? cleaned : '@' + cleaned;
  }

  function getActiveHandle() {
    const input = document.getElementById('mpTwitterHandleInput');
    if (input) {
      return normalizeHandle(input.value);
    }
    return normalizeHandle(localStorage.getItem(HANDLE_STORAGE_KEY) || '');
  }

  function applyHandleToTweetText(baseText, handle) {
    const cleaned = (baseText || '').replace(/\s*\|\s*@[\w._-]+$/gm, '').trimEnd();
    if (!handle) return cleaned;
    return cleaned + ' | ' + handle;
  }

  function drawRoundedRect(ctx, x, y, w, h, r) {
    const radius = Math.min(r, w / 2, h / 2);
    ctx.beginPath();
    ctx.moveTo(x + radius, y);
    ctx.lineTo(x + w - radius, y);
    ctx.quadraticCurveTo(x + w, y, x + w, y + radius);
    ctx.lineTo(x + w, y + h - radius);
    ctx.quadraticCurveTo(x + w, y + h, x + w - radius, y + h);
    ctx.lineTo(x + radius, y + h);
    ctx.quadraticCurveTo(x, y + h, x, y + h - radius);
    ctx.lineTo(x, y + radius);
    ctx.quadraticCurveTo(x, y, x + radius, y);
    ctx.closePath();
  }

  function truncateText(ctx, text, maxWidth) {
    if (!text) return '';
    if (ctx.measureText(text).width <= maxWidth) return text;
    let t = text;
    while (t.length > 3 && ctx.measureText(t + '…').width > maxWidth) {
      t = t.slice(0, -1);
    }
    return t + '…';
  }

  function renderSlipCard(canvas, payload, mode) {
    if (!canvas || !payload) return;

    const isWonCard = mode === 'won' && payload.status === 'Won';
    const theme = isWonCard
      ? PALETTES.Won
      : (PALETTES[payload.slotKind] || PALETTES.DailySafe);

    const legs = Array.isArray(payload.legs) ? payload.legs : [];
    const width = 1200;
    const rowHeight = 96;
    const headerHeight = 250;
    const proofRibbonHeight = 64;
    const footerHeight = 164;
    const height = Math.max(660, headerHeight + proofRibbonHeight + (legs.length * rowHeight) + footerHeight);

    const scale = 2;
    canvas.width = width * scale;
    canvas.height = height * scale;

    const ctx = canvas.getContext('2d');
    ctx.setTransform(scale, 0, 0, scale, 0, 0);

    // 1. Editorial obsidian backdrop + crisp structural grid
    ctx.fillStyle = '#090d12';
    ctx.fillRect(0, 0, width, height);

    ctx.strokeStyle = 'rgba(148, 163, 184, 0.05)';
    ctx.lineWidth = 1;
    for (let x = 60; x < width; x += 60) {
      ctx.beginPath();
      ctx.moveTo(x, 0);
      ctx.lineTo(x, height);
      ctx.stroke();
    }
    for (let y = 60; y < height; y += 60) {
      ctx.beginPath();
      ctx.moveTo(0, y);
      ctx.lineTo(width, y);
      ctx.stroke();
    }

    // Sharp outer border & left signal rail
    ctx.strokeStyle = '#1f2937';
    ctx.lineWidth = 2;
    ctx.strokeRect(18, 18, width - 36, height - 36);

    ctx.fillStyle = theme.accent;
    ctx.fillRect(18, 18, 8, height - 36);

    // 2. Top masthead row
    const padX = 64;
    const handle = getActiveHandle();
    const brandLabel = handle ? (payload.brandUrl + '  ·  ' + handle) : payload.brandUrl;

    ctx.font = '800 18px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
    ctx.fillStyle = theme.accent;
    ctx.fillText(theme.tag, padX, 74);

    ctx.font = '600 18px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
    ctx.fillStyle = '#94a3b8';
    const dateText = payload.slateDate.toUpperCase();
    const dateW = ctx.measureText(dateText).width;
    ctx.fillText(dateText, width - padX - dateW, 74);

    // Main title + giant tabular odds callout
    ctx.font = '800 54px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
    ctx.fillStyle = '#f8fafc';
    const headline = isWonCard
      ? (payload.slotName.toUpperCase() + ' LANDED')
      : payload.slotName.toUpperCase();
    ctx.fillText(headline, padX, 142);

    ctx.font = '500 20px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
    ctx.fillStyle = '#cbd5e1';
    const subline = isWonCard
      ? ('VERIFIED RESULT  ·  +' + Number(payload.realizedUnitsPnl || 0).toFixed(2) + 'u FLAT  ·  ' + payload.ledgerRecord)
      : (legs.length + (legs.length === 1 ? ' SELECTION' : ' SELECTIONS') + '  ·  MODEL EST. HIT ' + Number(payload.estimatedHitPct || 0).toFixed(1) + '%  ·  ' + brandLabel);
    ctx.fillText(truncateText(ctx, subline, 760), padX, 184);

    // Right odds pill box (sharp 4px corners)
    const oddsBoxW = 248;
    const oddsBoxH = 112;
    const oddsBoxX = width - padX - oddsBoxW;
    const oddsBoxY = 92;

    drawRoundedRect(ctx, oddsBoxX, oddsBoxY, oddsBoxW, oddsBoxH, 4);
    ctx.fillStyle = theme.accentSoft;
    ctx.fill();
    ctx.strokeStyle = theme.accentBorder;
    ctx.lineWidth = 2;
    ctx.stroke();

    ctx.font = '700 14px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
    ctx.fillStyle = theme.accent;
    ctx.fillText(isWonCard ? 'SETTLED ODDS' : 'COMBINED ODDS', oddsBoxX + 20, oddsBoxY + 32);

    ctx.font = '800 52px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
    ctx.fillStyle = '#f8fafc';
    ctx.fillText(Number(payload.combinedOdds || 0).toFixed(2) + 'x', oddsBoxX + 20, oddsBoxY + 90);

    // 3. Diagnostics Proof Ribbon
    const ribbonY = 224;
    drawRoundedRect(ctx, padX, ribbonY, width - (padX * 2), 48, 3);
    ctx.fillStyle = '#111827';
    ctx.fill();
    ctx.strokeStyle = '#1f2937';
    ctx.lineWidth = 1.5;
    ctx.stroke();

    const proofParts = [
      '✓ 0 COLD POCKETS',
      '✓ BOOKMAKER ALIGNED',
      '✓ ' + (payload.statBackedLegs || 0) + '/' + legs.length + ' STAT-BACKED'
    ];
    if ((payload.hotSliceLegs || 0) > 0) {
      proofParts.push('★ ' + payload.hotSliceLegs + ' HOT LEAGUE' + (payload.hotSliceLegs > 1 ? 'S' : ''));
    }

    ctx.font = '700 15px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
    ctx.fillStyle = '#e2e8f0';
    ctx.fillText(proofParts.join('     ·     '), padX + 20, ribbonY + 30);

    // 4. Fixture rows
    let currentY = headerHeight + proofRibbonHeight - 16;
    legs.forEach((leg, idx) => {
      const rowTop = currentY;
      const rowBg = idx % 2 === 0 ? '#0f1620' : '#0c1118';
      drawRoundedRect(ctx, padX, rowTop, width - (padX * 2), rowHeight - 12, 3);
      ctx.fillStyle = rowBg;
      ctx.fill();
      ctx.strokeStyle = leg.status === 'Won' ? 'rgba(16, 185, 129, 0.35)' : '#1e293b';
      ctx.lineWidth = 1;
      ctx.stroke();

      // Kickoff time / win / void check badge
      const isVoidLeg = leg.status === 'Void';
      const badgeX = padX + 18;
      const badgeY = rowTop + 20;
      drawRoundedRect(ctx, badgeX, badgeY, 82, 42, 3);
      ctx.fillStyle = leg.status === 'Won'
        ? 'rgba(16, 185, 129, 0.18)'
        : isVoidLeg
          ? 'rgba(245, 158, 11, 0.16)'
          : '#16202e';
      ctx.fill();

      ctx.font = '700 16px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
      ctx.fillStyle = leg.status === 'Won' ? '#10b981' : (isVoidLeg ? '#f59e0b' : '#94a3b8');
      const leftLabel = leg.status === 'Won' ? '✓ WON' : (isVoidLeg ? '⊘ VOID' : (leg.kickoff || 'TODAY'));
      ctx.fillText(leftLabel, badgeX + 10, badgeY + 27);

      // Match title & league
      const textX = badgeX + 102;
      ctx.font = '700 24px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
      ctx.fillStyle = '#f8fafc';
      ctx.fillText(truncateText(ctx, leg.home + ' vs ' + leg.away, 540), textX, rowTop + 37);

      ctx.font = '500 15px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
      ctx.fillStyle = '#94a3b8';
      const metaBits = [leg.league || 'Football'];
      if (leg.calPct) metaBits.push('Model ' + Number(leg.calPct).toFixed(0) + '%');
      if (leg.isHot) metaBits.push('Hot Slice');
      if (isWonCard && leg.score) metaBits.push('Result: ' + leg.score);
      ctx.fillText(truncateText(ctx, metaBits.join('  ·  '), 540), textX, rowTop + 66);

      // Right side: Pick pill + Odds
      const oddsText = isVoidLeg ? '@1.00' : ('@' + Number(leg.odds || 0).toFixed(2));
      ctx.font = '800 24px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
      const oddsWidth = ctx.measureText(oddsText).width;
      const oddsX = width - padX - 20 - oddsWidth;
      ctx.fillStyle = isVoidLeg ? '#f59e0b' : '#f8fafc';
      ctx.fillText(oddsText, oddsX, rowTop + 50);

      const pickLabel = (leg.pick || '').toUpperCase();
      ctx.font = '800 16px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
      const pickTextW = ctx.measureText(pickLabel).width;
      const pillW = Math.max(118, pickTextW + 28);
      const pillX = oddsX - pillW - 22;
      const pillY = rowTop + 21;

      drawRoundedRect(ctx, pillX, pillY, pillW, 40, 3);
      ctx.fillStyle = theme.accentSoft;
      ctx.fill();
      ctx.strokeStyle = theme.accentBorder;
      ctx.lineWidth = 1.5;
      ctx.stroke();

      ctx.fillStyle = theme.accent;
      ctx.fillText(pickLabel, pillX + (pillW - pickTextW) / 2, pillY + 26);

      currentY += rowHeight;
    });

    // 5. Footer Conversion Strip
    const footerY = height - footerHeight + 18;
    ctx.strokeStyle = '#1f2937';
    ctx.lineWidth = 1.5;
    ctx.beginPath();
    ctx.moveTo(padX, footerY);
    ctx.lineTo(width - padX, footerY);
    ctx.stroke();

    // Booking Code Box (left)
    const codeBoxY = footerY + 24;
    const hasCode = Boolean(payload.bookingCode);
    drawRoundedRect(ctx, padX, codeBoxY, 370, 82, 4);
    ctx.fillStyle = hasCode ? 'rgba(245, 158, 11, 0.14)' : '#111827';
    ctx.fill();
    ctx.strokeStyle = hasCode ? 'rgba(245, 158, 11, 0.6)' : '#1f2937';
    ctx.lineWidth = 2;
    ctx.stroke();

    ctx.font = '700 13px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
    ctx.fillStyle = hasCode ? '#f59e0b' : '#94a3b8';
    ctx.fillText('SPORTYBET BOOKING CODE', padX + 20, codeBoxY + 28);

    ctx.font = '800 34px "JetBrains Mono", Menlo, Consolas, monospace';
    ctx.fillStyle = '#f8fafc';
    ctx.fillText(hasCode ? payload.bookingCode : 'LIVE ON SITE', padX + 20, codeBoxY + 66);

    // Site CTA (right)
    const ctaRightX = width - padX;
    ctx.textAlign = 'right';
    ctx.font = '800 28px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
    ctx.fillStyle = '#f8fafc';
    ctx.fillText(payload.brandUrl, ctaRightX, codeBoxY + 34);

    ctx.font = '600 16px Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif';
    ctx.fillStyle = '#94a3b8';
    const footerSub = handle
      ? ('Follow ' + handle + ' · Live Calibration & Free Picks')
      : 'Live Calibration · Diagnostics-Verified Football Picks';
    ctx.fillText(footerSub, ctaRightX, codeBoxY + 66);
    ctx.textAlign = 'left';
  }

  function renderAllCards() {
    const handle = getActiveHandle();

    document.querySelectorAll('[data-tweet-template]').forEach((textarea) => {
      const base = textarea.getAttribute('data-tweet-template') || '';
      textarea.value = applyHandleToTweetText(base, handle);
      updateCharCounter(textarea);
    });

    document.querySelectorAll('canvas[data-card-payload]').forEach((canvas) => {
      try {
        const payload = JSON.parse(canvas.getAttribute('data-card-payload') || '{}');
        const mode = canvas.getAttribute('data-card-mode') || 'prematch';
        renderSlipCard(canvas, payload, mode);
      } catch (err) {
        console.error('Failed to render Twitter slip card:', err);
      }
    });
  }

  function updateCharCounter(textarea) {
    const id = textarea.getAttribute('data-counter-target');
    if (!id) return;
    const counterEl = document.getElementById(id);
    if (!counterEl) return;
    const len = textarea.value.length;
    counterEl.textContent = len + ' chars';
    counterEl.classList.toggle('is-long', len > 280);
  }

  function flashButton(btn, label) {
    if (!btn) return;
    const original = btn.getAttribute('data-original-label') || btn.textContent;
    btn.setAttribute('data-original-label', original);
    btn.textContent = label;
    btn.classList.add('is-copied');
    setTimeout(() => {
      btn.textContent = original;
      btn.classList.remove('is-copied');
    }, 1800);
  }

  function downloadCanvasPng(canvas, filename) {
    canvas.toBlob((blob) => {
      if (!blob) return;
      const url = URL.createObjectURL(blob);
      const a = document.createElement('a');
      a.href = url;
      a.download = filename;
      document.body.appendChild(a);
      a.click();
      a.remove();
      setTimeout(() => URL.revokeObjectURL(url), 1500);
    }, 'image/png');
  }

  async function copyCanvasPng(canvas, btn, fallbackFilename) {
    if (!navigator.clipboard || typeof ClipboardItem === 'undefined') {
      downloadCanvasPng(canvas, fallbackFilename);
      flashButton(btn, 'Saved PNG');
      return;
    }

    try {
      const blob = await new Promise((resolve) => canvas.toBlob(resolve, 'image/png'));
      if (!blob) return;
      await navigator.clipboard.write([new ClipboardItem({ 'image/png': blob })]);
      flashButton(btn, 'Image Copied ✓');
    } catch {
      downloadCanvasPng(canvas, fallbackFilename);
      flashButton(btn, 'Saved PNG');
    }
  }

  function init() {
    const handleInput = document.getElementById('mpTwitterHandleInput');
    if (handleInput) {
      const stored = localStorage.getItem(HANDLE_STORAGE_KEY);
      if (stored !== null && stored.trim().length > 0) {
        handleInput.value = stored;
      }

      handleInput.addEventListener('input', () => {
        const val = handleInput.value.trim();
        if (val) {
          localStorage.setItem(HANDLE_STORAGE_KEY, val);
        } else {
          localStorage.removeItem(HANDLE_STORAGE_KEY);
        }
        renderAllCards();
      });
    }

    document.querySelectorAll('[data-tweet-template]').forEach((textarea) => {
      textarea.addEventListener('input', () => updateCharCounter(textarea));
    });

    document.querySelectorAll('[data-copy-target]').forEach((btn) => {
      btn.addEventListener('click', async () => {
        const targetId = btn.getAttribute('data-copy-target');
        const el = targetId ? document.getElementById(targetId) : null;
        if (!el) return;
        const text = 'value' in el ? el.value : el.textContent;
        try {
          await navigator.clipboard.writeText(text || '');
          flashButton(btn, 'Copied ✓');
        } catch {
          if (typeof el.select === 'function') {
            el.select();
            document.execCommand('copy');
            flashButton(btn, 'Copied ✓');
          }
        }
      });
    });

    document.querySelectorAll('[data-copy-text]').forEach((btn) => {
      btn.addEventListener('click', async () => {
        const text = btn.getAttribute('data-copy-text') || '';
        try {
          await navigator.clipboard.writeText(text);
          flashButton(btn, 'Copied ✓');
        } catch {
          flashButton(btn, text);
        }
      });
    });

    document.querySelectorAll('[data-download-canvas]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const canvasId = btn.getAttribute('data-download-canvas');
        const filename = btn.getAttribute('data-filename') || 'matchpredictor-slip.png';
        const canvas = canvasId ? document.getElementById(canvasId) : null;
        if (canvas) {
          downloadCanvasPng(canvas, filename);
          flashButton(btn, 'Downloaded ✓');
        }
      });
    });

    document.querySelectorAll('[data-copy-canvas]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const canvasId = btn.getAttribute('data-copy-canvas');
        const filename = btn.getAttribute('data-filename') || 'matchpredictor-slip.png';
        const canvas = canvasId ? document.getElementById(canvasId) : null;
        if (canvas) {
          copyCanvasPng(canvas, btn, filename);
        }
      });
    });

    document.querySelectorAll('[data-card-mode-toggle]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const canvasId = btn.getAttribute('data-card-mode-toggle');
        const mode = btn.getAttribute('data-mode') || 'prematch';
        const canvas = canvasId ? document.getElementById(canvasId) : null;
        if (!canvas) return;
        canvas.setAttribute('data-card-mode', mode);
        const group = btn.closest('.mp-ts-mode-group');
        if (group) {
          group.querySelectorAll('[data-card-mode-toggle]').forEach((b) => b.classList.remove('active'));
        }
        btn.classList.add('active');
        try {
          const payload = JSON.parse(canvas.getAttribute('data-card-payload') || '{}');
          renderSlipCard(canvas, payload, mode);
        } catch {
          // ignore
        }
      });
    });

    // History row quick PNG export
    const modalCanvas = document.getElementById('mpHistoryExportCanvas');
    document.querySelectorAll('[data-history-export]').forEach((btn) => {
      btn.addEventListener('click', () => {
        if (!modalCanvas) return;
        try {
          const payload = JSON.parse(btn.getAttribute('data-history-export') || '{}');
          const mode = payload.status === 'Won' ? 'won' : 'prematch';
          renderSlipCard(modalCanvas, payload, mode);
          const slug = (payload.slotKind || 'slip').toLowerCase() + '-' + (payload.slateIso || 'card') + (mode === 'won' ? '-won' : '');
          downloadCanvasPng(modalCanvas, 'matchpredictor-' + slug + '.png');
          flashButton(btn, 'PNG Saved ✓');
        } catch (err) {
          console.error('History card export failed:', err);
        }
      });
    });

    if (document.fonts && document.fonts.ready) {
      document.fonts.ready.then(renderAllCards);
    } else {
      renderAllCards();
    }
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', init);
  } else {
    init();
  }
})();
