(function () {
    'use strict';

    window.copySlipCode = function (code, btn) {
        if (!code) return;
        if (!navigator.clipboard || typeof navigator.clipboard.writeText !== 'function') {
            fallbackCopy(code, btn);
            return;
        }
        navigator.clipboard.writeText(code)
            .then(function () { showCopied(btn); })
            .catch(function () { fallbackCopy(code, btn); });
    };

    function fallbackCopy(code, btn) {
        var textArea = document.createElement('textarea');
        textArea.value = code;
        textArea.style.position = 'fixed';
        textArea.style.opacity = '0';
        document.body.appendChild(textArea);
        textArea.select();
        try {
            document.execCommand('copy');
            showCopied(btn);
        } catch (err) {
            // Clipboard blocked
        }
        document.body.removeChild(textArea);
    }

    function showCopied(btn) {
        if (!btn) return;
        var span = btn.querySelector('span');
        var original = span ? span.textContent : btn.textContent;
        if (span) span.textContent = 'Copied!';
        else btn.textContent = 'Copied!';
        btn.style.borderColor = '#10b981';
        btn.style.color = '#34d399';
        setTimeout(function () {
            if (span) span.textContent = original;
            else btn.textContent = original;
            btn.style.borderColor = '';
            btn.style.color = '';
        }, 2000);
    }

    function getAntiforgeryToken() {
        var input = document.querySelector('input[name="__RequestVerificationToken"]');
        return input ? input.value : '';
    }

    function escapeHtml(value) {
        return String(value ?? '')
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    function extractSelectionFromCheckbox(cb) {
        return {
            predictionId: cb.dataset.predictionId ? Number(cb.dataset.predictionId) : null,
            homeTeam: cb.dataset.home || '',
            awayTeam: cb.dataset.away || '',
            league: cb.dataset.league || '',
            market: cb.dataset.market || '',
            prediction: cb.dataset.prediction || '',
            matchDateTimeUtc: cb.dataset.matchDatetimeUtc || null
        };
    }

    function updateSelectedCount(slipId) {
        var card = document.querySelector('[data-synergy-card="' + slipId + '"]');
        if (!card) return;
        var checked = card.querySelectorAll('.mp-synergy-pick-checkbox:checked').length;
        var counter = card.querySelector('[data-selected-count="' + slipId + '"]');
        if (counter) counter.textContent = String(checked);
    }

    function renderResultMessage(box, text, isError) {
        if (!box) return;
        box.classList.remove('d-none');
        var span = document.createElement('span');
        span.className = isError ? 'mp-cherrypick-err' : '';
        span.textContent = text;
        box.replaceChildren(span);
    }

    function renderBookingSuccess(box, bookingCode, bookingUrl, legCount) {
        if (!box) return;
        box.classList.remove('d-none');
        var wrap = document.createElement('div');
        wrap.className = 'mp-cherrypick-success';

        var label = document.createElement('span');
        label.appendChild(document.createTextNode('Custom Code (' + Number(legCount) + ' legs): '));
        var codeEl = document.createElement('code');
        codeEl.textContent = bookingCode;
        label.appendChild(codeEl);
        wrap.appendChild(label);

        var actions = document.createElement('div');
        actions.className = 'mp-code-btn-group';

        var copyBtn = document.createElement('button');
        copyBtn.type = 'button';
        copyBtn.className = 'mp-btn-copy mp-btn-xs';
        var copySpan = document.createElement('span');
        copySpan.textContent = 'Copy';
        copyBtn.appendChild(copySpan);
        copyBtn.addEventListener('click', function () {
            window.copySlipCode(bookingCode, copyBtn);
        });
        actions.appendChild(copyBtn);

        var link = document.createElement('a');
        link.href = bookingUrl && /^https?:\/\//i.test(bookingUrl)
            ? bookingUrl
            : 'https://www.sportybet.com/ng/?shareCode=' + encodeURIComponent(bookingCode);
        link.target = '_blank';
        link.rel = 'noopener noreferrer';
        link.className = 'mp-btn-sporty mp-btn-xs';
        link.textContent = 'Open \u2192';
        actions.appendChild(link);

        wrap.appendChild(actions);
        box.replaceChildren(wrap);
    }

    async function bookCustomList(slipId, selections, btn) {
        var resultBox = document.getElementById('custom-book-result-' + slipId);
        if (!selections || selections.length === 0) {
            renderResultMessage(resultBox, 'Select at least one fixture first.', true);
            return;
        }

        var originalLabel = btn ? btn.textContent : '';
        if (btn) {
            btn.disabled = true;
            btn.textContent = 'Booking ' + selections.length + '...';
        }

        try {
            var res = await fetch('/Admin/Selections?handler=BookCustomSelections', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    'RequestVerificationToken': getAntiforgeryToken()
                },
                body: JSON.stringify({ selections: selections })
            });
            var data = await res.json();
            if (data && data.success && data.bookingCode) {
                renderBookingSuccess(
                    resultBox,
                    String(data.bookingCode),
                    data.bookingUrl ? String(data.bookingUrl) : '',
                    data.bookedCount || selections.length);
            } else {
                renderResultMessage(
                    resultBox,
                    (data && data.message) ? String(data.message) : 'Could not generate SportyBet code.',
                    true);
            }
        } catch (err) {
            renderResultMessage(resultBox, 'Booking request failed. Please try again.', true);
        } finally {
            if (btn) {
                btn.disabled = false;
                btn.textContent = originalLabel;
            }
        }
    }

    window.bookSelectedSynergyPicks = function (slipId, btn) {
        var card = document.querySelector('[data-synergy-card="' + slipId + '"]');
        if (!card) return;
        var checked = Array.prototype.slice.call(card.querySelectorAll('.mp-synergy-pick-checkbox:checked'));
        bookCustomList(slipId, checked.map(extractSelectionFromCheckbox), btn);
    };

    window.bookTopSynergyPicks = function (slipId, count, btn) {
        var card = document.querySelector('[data-synergy-card="' + slipId + '"]');
        if (!card) return;
        var allBoxes = Array.prototype.slice.call(card.querySelectorAll('.mp-synergy-pick-checkbox'));
        allBoxes.forEach(function (cb, idx) {
            cb.checked = idx < count;
        });
        updateSelectedCount(slipId);
        var topBoxes = allBoxes.slice(0, count);
        bookCustomList(slipId, topBoxes.map(extractSelectionFromCheckbox), btn);
    };

    document.addEventListener('DOMContentLoaded', function () {
        document.addEventListener('change', function (e) {
            if (e.target && e.target.classList && e.target.classList.contains('mp-synergy-pick-checkbox')) {
                var slipId = e.target.dataset.slipId;
                if (slipId) updateSelectedCount(slipId);
            }
        });

        var refreshForm = document.getElementById('synergyRefreshForm');
        var refreshBtn = document.getElementById('synergyRefreshBtn');
        if (refreshForm && refreshBtn) {
            refreshForm.addEventListener('submit', function () {
                refreshBtn.disabled = true;
                var label = refreshBtn.querySelector('.mp-refresh-btn-label');
                if (label) label.textContent = 'Refreshing...';
            });
        }
    });
})();
