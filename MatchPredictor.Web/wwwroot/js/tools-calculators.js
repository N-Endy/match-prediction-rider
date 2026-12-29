(function (global) {
    "use strict";

    function factorial(n) {
        let result = 1;
        for (let i = 2; i <= n; i++) {
            result *= i;
        }
        return result;
    }

    function poissonPmf(k, lambda) {
        if (lambda <= 0) {
            return k === 0 ? 1 : 0;
        }
        return (Math.exp(-lambda) * Math.pow(lambda, k)) / factorial(k);
    }

    function dixonColesTau(x, y, lambdaHome, lambdaAway, rho) {
        if (x === 0 && y === 0) return Math.max(0.01, 1 - lambdaHome * lambdaAway * rho);
        if (x === 0 && y === 1) return Math.max(0.01, 1 + lambdaHome * rho);
        if (x === 1 && y === 0) return Math.max(0.01, 1 + lambdaAway * rho);
        if (x === 1 && y === 1) return Math.max(0.01, 1 - rho);
        return 1;
    }

    function computePoissonMatrix(lambdaHome, lambdaAway, rho, maxGoals) {
        const lh = Math.max(0.05, Math.min(6.0, Number(lambdaHome) || 0));
        const la = Math.max(0.05, Math.min(6.0, Number(lambdaAway) || 0));
        const r = Number.isFinite(Number(rho)) ? Math.max(-0.35, Math.min(0.25, Number(rho))) : -0.11;
        const cap = Number.isInteger(maxGoals) && maxGoals >= 5 ? maxGoals : 8;

        const rawMatrix = [];
        let total = 0;

        for (let h = 0; h <= cap; h++) {
            const row = [];
            const ph = poissonPmf(h, lh);
            for (let a = 0; a <= cap; a++) {
                const pa = poissonPmf(a, la);
                const tau = dixonColesTau(h, a, lh, la, r);
                const p = Math.max(0, ph * pa * tau);
                row.push(p);
                total += p;
            }
            rawMatrix.push(row);
        }

        const norm = total > 0 ? total : 1;
        let homeWin = 0;
        let draw = 0;
        let awayWin = 0;
        let bttsYes = 0;
        let over15 = 0;
        let over25 = 0;
        let over35 = 0;
        const allScorelines = [];

        const displayCap = Math.min(5, cap);
        const displayMatrix = [];

        for (let h = 0; h <= cap; h++) {
            const dispRow = [];
            for (let a = 0; a <= cap; a++) {
                const p = rawMatrix[h][a] / norm;
                if (h > a) homeWin += p;
                else if (h === a) draw += p;
                else awayWin += p;

                if (h >= 1 && a >= 1) bttsYes += p;
                if (h + a >= 2) over15 += p;
                if (h + a >= 3) over25 += p;
                if (h + a >= 4) over35 += p;

                if (h <= displayCap && a <= displayCap) {
                    dispRow.push(p);
                    allScorelines.push({ home: h, away: a, prob: p });
                }
            }
            if (h <= displayCap) {
                displayMatrix.push(dispRow);
            }
        }

        allScorelines.sort((a, b) => b.prob - a.prob);

        return {
            lambdaHome: lh,
            lambdaAway: la,
            rho: r,
            homeWin,
            draw,
            awayWin,
            doubleChance1X: homeWin + draw,
            doubleChanceX2: awayWin + draw,
            doubleChance12: homeWin + awayWin,
            bttsYes,
            bttsNo: Math.max(0, 1 - bttsYes),
            over15,
            under15: Math.max(0, 1 - over15),
            over25,
            under25: Math.max(0, 1 - over25),
            over35,
            under35: Math.max(0, 1 - over35),
            matrix: displayMatrix,
            topScorelines: allScorelines.slice(0, 6)
        };
    }

    function solvePowerMethod(rawImplied) {
        let low = 0.05;
        let high = 10.0;
        for (let iter = 0; iter < 60; iter++) {
            const mid = (low + high) / 2;
            let sum = 0;
            for (let i = 0; i < rawImplied.length; i++) {
                sum += Math.pow(rawImplied[i], mid);
            }
            if (sum > 1) {
                low = mid;
            } else {
                high = mid;
            }
        }
        const k = (low + high) / 2;
        const powered = rawImplied.map(p => Math.pow(p, k));
        const sum = powered.reduce((acc, v) => acc + v, 0) || 1;
        return powered.map(v => v / sum);
    }

    function solveShinMethod(rawImplied) {
        const sumRaw = rawImplied.reduce((acc, v) => acc + v, 0);
        if (sumRaw <= 1.00001) {
            return rawImplied.map(p => p / sumRaw);
        }

        function shinProbsForZ(z) {
            const denom = 2 * (1 - z);
            return rawImplied.map(q => {
                const disc = z * z + 4 * (1 - z) * ((q * q) / sumRaw);
                return (Math.sqrt(Math.max(0, disc)) - z) / denom;
            });
        }

        let low = 0.0;
        let high = 0.99;
        for (let iter = 0; iter < 60; iter++) {
            const mid = (low + high) / 2;
            const probs = shinProbsForZ(mid);
            const sum = probs.reduce((acc, v) => acc + v, 0);
            if (sum > 1) {
                low = mid;
            } else {
                high = mid;
            }
        }

        const z = (low + high) / 2;
        const rawShin = shinProbsForZ(z);
        const total = rawShin.reduce((acc, v) => acc + v, 0) || 1;
        return {
            z,
            probs: rawShin.map(p => p / total)
        };
    }

    function deVigMarket(oddsList) {
        if (!Array.isArray(oddsList) || oddsList.length < 2) {
            return null;
        }
        const cleanOdds = oddsList.map(o => Number(o));
        if (cleanOdds.some(o => !Number.isFinite(o) || o <= 1.001)) {
            return null;
        }

        const rawImplied = cleanOdds.map(o => 1 / o);
        const overround = rawImplied.reduce((acc, v) => acc + v, 0);
        const marginPercent = (overround - 1) * 100;

        const proportional = rawImplied.map(p => p / overround);
        const power = solvePowerMethod(rawImplied);
        const shinResult = solveShinMethod(rawImplied);
        const shin = Array.isArray(shinResult) ? shinResult : shinResult.probs;
        const shinZ = Array.isArray(shinResult) ? 0 : shinResult.z;

        const toFairOdds = probs => probs.map(p => (p > 0.0001 ? 1 / p : 999));

        return {
            odds: cleanOdds,
            rawImplied,
            overround,
            marginPercent,
            shinZ,
            proportional,
            proportionalFairOdds: toFairOdds(proportional),
            power,
            powerFairOdds: toFairOdds(power),
            shin,
            shinFairOdds: toFairOdds(shin)
        };
    }

    function evaluateCalibration(rows) {
        if (!Array.isArray(rows) || rows.length === 0) {
            return null;
        }

        const valid = [];
        for (let i = 0; i < rows.length; i++) {
            const p = Number(rows[i].prob);
            const y = Number(rows[i].outcome);
            if (Number.isFinite(p) && p >= 0 && p <= 1 && (y === 0 || y === 1)) {
                valid.push({ prob: p, outcome: y });
            }
        }

        if (valid.length === 0) {
            return null;
        }

        const n = valid.length;
        let brierSum = 0;
        let logLossSum = 0;
        let hits = 0;
        let probSum = 0;

        const bins = [
            { label: "0–20%", min: 0, max: 0.2, count: 0, probSum: 0, hitSum: 0 },
            { label: "20–40%", min: 0.2, max: 0.4, count: 0, probSum: 0, hitSum: 0 },
            { label: "40–60%", min: 0.4, max: 0.6, count: 0, probSum: 0, hitSum: 0 },
            { label: "60–80%", min: 0.6, max: 0.8, count: 0, probSum: 0, hitSum: 0 },
            { label: "80–100%", min: 0.8, max: 1.0001, count: 0, probSum: 0, hitSum: 0 }
        ];

        for (let i = 0; i < n; i++) {
            const p = valid[i].prob;
            const y = valid[i].outcome;
            const clampedP = Math.max(1e-6, Math.min(1 - 1e-6, p));

            brierSum += Math.pow(p - y, 2);
            logLossSum += -(y * Math.log(clampedP) + (1 - y) * Math.log(1 - clampedP));
            hits += y;
            probSum += p;

            for (let b = 0; b < bins.length; b++) {
                if (p >= bins[b].min && p < bins[b].max) {
                    bins[b].count++;
                    bins[b].probSum += p;
                    bins[b].hitSum += y;
                    break;
                }
            }
        }

        let ece = 0;
        const binResults = bins.map(b => {
            const avgProb = b.count > 0 ? b.probSum / b.count : 0;
            const actualRate = b.count > 0 ? b.hitSum / b.count : 0;
            if (b.count > 0) {
                ece += (b.count / n) * Math.abs(actualRate - avgProb);
            }
            return {
                label: b.label,
                count: b.count,
                avgProb,
                actualRate
            };
        });

        const avgPredictedProb = probSum / n;
        const hitRate = hits / n;

        return {
            count: n,
            hits,
            hitRate,
            avgPredictedProb,
            calibrationGap: hitRate - avgPredictedProb,
            brierScore: brierSum / n,
            logLoss: logLossSum / n,
            ece,
            bins: binResults
        };
    }

    function fmtPct(v) {
        return `${(v * 100).toFixed(1)}%`;
    }

    function fmtOdds(p) {
        if (!Number.isFinite(p) || p <= 0.001) return "—";
        return (1 / p).toFixed(2);
    }

    function initPoissonCalculator() {
        const root = document.getElementById("poissonCalculatorApp");
        if (!root) return;

        const homeInput = document.getElementById("pcHomeXg");
        const awayInput = document.getElementById("pcAwayXg");
        const rhoInput = document.getElementById("pcRho");
        const rhoValueLabel = document.getElementById("pcRhoLabel");
        const presetButtons = root.querySelectorAll("[data-xg-preset]");

        function render() {
            const result = computePoissonMatrix(homeInput.value, awayInput.value, rhoInput.value, 8);
            if (rhoValueLabel) {
                rhoValueLabel.textContent = result.rho.toFixed(2);
            }

            const setText = (id, text) => {
                const el = document.getElementById(id);
                if (el) el.textContent = text;
            };

            setText("pcHomeWinProb", fmtPct(result.homeWin));
            setText("pcHomeWinOdds", fmtOdds(result.homeWin));
            setText("pcDrawProb", fmtPct(result.draw));
            setText("pcDrawOdds", fmtOdds(result.draw));
            setText("pcAwayWinProb", fmtPct(result.awayWin));
            setText("pcAwayWinOdds", fmtOdds(result.awayWin));

            setText("pcBttsYes", `${fmtPct(result.bttsYes)} (${fmtOdds(result.bttsYes)})`);
            setText("pcBttsNo", `${fmtPct(result.bttsNo)} (${fmtOdds(result.bttsNo)})`);
            setText("pcOver15", `${fmtPct(result.over15)} (${fmtOdds(result.over15)})`);
            setText("pcOver25", `${fmtPct(result.over25)} (${fmtOdds(result.over25)})`);
            setText("pcUnder25", `${fmtPct(result.under25)} (${fmtOdds(result.under25)})`);
            setText("pcOver35", `${fmtPct(result.over35)} (${fmtOdds(result.over35)})`);
            setText("pcDc1X", `${fmtPct(result.doubleChance1X)} (${fmtOdds(result.doubleChance1X)})`);
            setText("pcDcX2", `${fmtPct(result.doubleChanceX2)} (${fmtOdds(result.doubleChanceX2)})`);

            const topWrap = document.getElementById("pcTopScorelines");
            if (topWrap) {
                topWrap.innerHTML = result.topScorelines
                    .map(s => `<span class="mp-tool-score-pill"><strong>${s.home}–${s.away}</strong> ${fmtPct(s.prob)}</span>`)
                    .join("");
            }

            const heatmapBody = document.getElementById("pcHeatmapBody");
            if (heatmapBody) {
                const maxP = Math.max(...result.matrix.flat(), 0.01);
                heatmapBody.innerHTML = result.matrix.map((row, h) => {
                    const cells = row.map((p, a) => {
                        const intensity = Math.min(1, p / maxP);
                        const bg = `rgba(16, 185, 129, ${(0.06 + intensity * 0.42).toFixed(3)})`;
                        const border = intensity > 0.72 ? "1px solid rgba(52, 211, 153, 0.7)" : "1px solid rgba(148, 163, 184, 0.14)";
                        return `<td style="background:${bg};border:${border};" title="Home ${h} – Away ${a}: ${fmtPct(p)}">${(p * 100).toFixed(1)}%</td>`;
                    }).join("");
                    return `<tr><th>H ${h}</th>${cells}</tr>`;
                }).join("");
            }
        }

        [homeInput, awayInput, rhoInput].forEach(el => el?.addEventListener("input", render));
        presetButtons.forEach(btn => {
            btn.addEventListener("click", () => {
                homeInput.value = btn.dataset.homeXg || "1.60";
                awayInput.value = btn.dataset.awayXg || "1.15";
                if (btn.dataset.rho) {
                    rhoInput.value = btn.dataset.rho;
                }
                render();
            });
        });

        render();
    }

    function initFairOddsCalculator() {
        const root = document.getElementById("fairOddsCalculatorApp");
        if (!root) return;

        const modeButtons = root.querySelectorAll("[data-devig-mode]");
        const odds3Wrap = document.getElementById("foThirdOutcomeWrap");
        const label1 = document.getElementById("foLabel1");
        const label2 = document.getElementById("foLabel2");
        const input1 = document.getElementById("foOdds1");
        const input2 = document.getElementById("foOdds2");
        const input3 = document.getElementById("foOdds3");
        const modelProbInput = document.getElementById("foModelProb");
        const tableBody = document.getElementById("foResultTableBody");
        const summaryOverround = document.getElementById("foOverround");
        const summaryMargin = document.getElementById("foMargin");
        const summaryShinZ = document.getElementById("foShinZ");
        const edgeBox = document.getElementById("foEdgeReadout");
        const errorBox = document.getElementById("foErrorBox");

        let mode = "3way";

        function render() {
            const labels = mode === "3way" ? ["Home Win (1)", "Draw (X)", "Away Win (2)"] : ["Outcome A (e.g. Over 2.5 / BTTS Yes)", "Outcome B (e.g. Under 2.5 / BTTS No)"];
            const oddsList = mode === "3way"
                ? [input1.value, input2.value, input3.value]
                : [input1.value, input2.value];

            const res = deVigMarket(oddsList);
            if (!res) {
                if (errorBox) errorBox.style.display = "block";
                return;
            }
            if (errorBox) errorBox.style.display = "none";

            if (summaryOverround) summaryOverround.textContent = `${(res.overround * 100).toFixed(2)}%`;
            if (summaryMargin) summaryMargin.textContent = `+${res.marginPercent.toFixed(2)}%`;
            if (summaryShinZ) summaryShinZ.textContent = res.shinZ.toFixed(4);

            if (tableBody) {
                tableBody.innerHTML = labels.map((lbl, idx) => `
                    <tr>
                        <td><strong>${lbl}</strong></td>
                        <td>${res.odds[idx].toFixed(2)}</td>
                        <td>${fmtPct(res.rawImplied[idx])}</td>
                        <td>${fmtPct(res.proportional[idx])} <span class="mp-tool-muted">(${res.proportionalFairOdds[idx].toFixed(2)})</span></td>
                        <td>${fmtPct(res.power[idx])} <span class="mp-tool-muted">(${res.powerFairOdds[idx].toFixed(2)})</span></td>
                        <td class="mp-tool-highlight-cell"><strong>${fmtPct(res.shin[idx])}</strong> <span class="mp-tool-muted">(${res.shinFairOdds[idx].toFixed(2)})</span></td>
                    </tr>
                `).join("");
            }

            if (edgeBox && modelProbInput) {
                const rawModelPct = Number(modelProbInput.value);
                if (Number.isFinite(rawModelPct) && rawModelPct > 0 && rawModelPct < 100) {
                    const modelP = rawModelPct / 100;
                    const fairP = res.shin[0];
                    const edgePts = (modelP - fairP) * 100;
                    const evPct = (modelP * res.odds[0] - 1) * 100;
                    const edgeClass = edgePts >= 0 ? "mp-tool-positive" : "mp-tool-negative";
                    edgeBox.innerHTML = `
                        <span>Outcome 1 vs. Shin Fair Baseline: <strong class="${edgeClass}">${edgePts >= 0 ? "+" : ""}${edgePts.toFixed(2)} pp edge</strong></span>
                        <span>Implied Expected Value at ${res.odds[0].toFixed(2)}: <strong class="${evPct >= 0 ? "mp-tool-positive" : "mp-tool-negative"}">${evPct >= 0 ? "+" : ""}${evPct.toFixed(2)}% EV</strong></span>
                    `;
                } else {
                    edgeBox.innerHTML = "<span>Enter an optional model probability (1–99%) for Outcome 1 to compute statistical edge vs. the Shin fair baseline.</span>";
                }
            }
        }

        modeButtons.forEach(btn => {
            btn.addEventListener("click", () => {
                mode = btn.dataset.devigMode === "2way" ? "2way" : "3way";
                modeButtons.forEach(b => b.classList.toggle("active", b === btn));
                if (odds3Wrap) odds3Wrap.style.display = mode === "3way" ? "" : "none";
                if (mode === "2way") {
                    if (label1) label1.textContent = "Outcome A Odds (e.g. Over 2.5)";
                    if (label2) label2.textContent = "Outcome B Odds (e.g. Under 2.5)";
                    input1.value = "1.90";
                    input2.value = "1.95";
                } else {
                    if (label1) label1.textContent = "Home Win (1) Odds";
                    if (label2) label2.textContent = "Draw (X) Odds";
                    input1.value = "2.10";
                    input2.value = "3.40";
                    input3.value = "3.50";
                }
                render();
            });
        });

        [input1, input2, input3, modelProbInput].forEach(el => el?.addEventListener("input", render));
        render();
    }

    function initCalibrationCalculator() {
        const root = document.getElementById("calibrationCalculatorApp");
        if (!root) return;

        const textarea = document.getElementById("calInputRows");
        const loadWellCalibratedBtn = document.getElementById("calPresetGood");
        const loadOverconfidentBtn = document.getElementById("calPresetOver");
        const binsContainer = document.getElementById("calBinsContainer");

        const sampleGood = [
            "0.72, 1",
            "0.68, 1",
            "0.65, 0",
            "0.78, 1",
            "0.61, 1",
            "0.55, 0",
            "0.58, 1",
            "0.82, 1",
            "0.42, 0",
            "0.35, 0",
            "0.28, 1",
            "0.74, 1"
        ].join("\n");

        const sampleOverconfident = [
            "0.88, 1",
            "0.85, 0",
            "0.91, 1",
            "0.82, 0",
            "0.79, 0",
            "0.76, 1",
            "0.84, 1",
            "0.90, 0",
            "0.75, 1",
            "0.80, 0",
            "0.72, 1",
            "0.86, 0"
        ].join("\n");

        function parseRows(raw) {
            return String(raw || "")
                .split(/\r?\n/)
                .map(line => line.trim())
                .filter(Boolean)
                .map(line => {
                    const parts = line.split(/[,;\s]+/).filter(Boolean);
                    if (parts.length < 2) return null;
                    let p = Number(parts[0]);
                    if (p > 1 && p <= 100) p = p / 100;
                    const y = Number(parts[1]);
                    return { prob: p, outcome: y };
                })
                .filter(Boolean);
        }

        function render() {
            const rows = parseRows(textarea.value);
            const res = evaluateCalibration(rows);
            const setText = (id, text) => {
                const el = document.getElementById(id);
                if (el) el.textContent = text;
            };

            if (!res) {
                setText("calCount", "0");
                setText("calBrier", "—");
                setText("calLogLoss", "—");
                setText("calEce", "—");
                setText("calVerdict", "Enter at least one valid line formatted as probability, outcome (e.g. 0.72, 1).");
                if (binsContainer) binsContainer.innerHTML = "";
                return;
            }

            setText("calCount", `${res.count} (${res.hits} landed · ${fmtPct(res.hitRate)})`);
            setText("calBrier", res.brierScore.toFixed(4));
            setText("calLogLoss", res.logLoss.toFixed(4));
            setText("calEce", `${(res.ece * 100).toFixed(1)} pp`);

            let verdict = "Well-calibrated forecast sample.";
            if (res.brierScore >= 0.25) {
                verdict = "Brier score ≥ 0.2500 indicates severe miscalibration (worse than a naive 50/50 baseline).";
            } else if (res.calibrationGap < -0.07) {
                verdict = `Overconfident sample: predicted average (${fmtPct(res.avgPredictedProb)}) exceeds realized hit rate (${fmtPct(res.hitRate)}).`;
            } else if (res.calibrationGap > 0.07) {
                verdict = `Underconfident sample: realized hit rate (${fmtPct(res.hitRate)}) exceeds predicted average (${fmtPct(res.avgPredictedProb)}).`;
            } else if (res.brierScore < 0.20) {
                verdict = "Strong sharpness and calibration (Brier < 0.2000).";
            }
            setText("calVerdict", verdict);

            if (binsContainer) {
                binsContainer.innerHTML = res.bins.map(b => {
                    if (b.count === 0) {
                        return `<div class="mp-cal-bin-row mp-cal-bin-empty"><span>${b.label}</span><span class="mp-tool-muted">0 samples</span></div>`;
                    }
                    const predW = Math.round(b.avgProb * 100);
                    const actW = Math.round(b.actualRate * 100);
                    return `
                        <div class="mp-cal-bin-row">
                            <div class="mp-cal-bin-head">
                                <strong>${b.label}</strong>
                                <span>n=${b.count} · Predicted ${fmtPct(b.avgProb)} vs Actual ${fmtPct(b.actualRate)}</span>
                            </div>
                            <div class="mp-cal-bars">
                                <div class="mp-cal-bar-track"><div class="mp-cal-bar-pred" style="width:${predW}%;" title="Avg predicted ${fmtPct(b.avgProb)}"></div></div>
                                <div class="mp-cal-bar-track"><div class="mp-cal-bar-actual" style="width:${actW}%;" title="Actual hit rate ${fmtPct(b.actualRate)}"></div></div>
                            </div>
                        </div>
                    `;
                }).join("");
            }
        }

        if (textarea && !textarea.value.trim()) {
            textarea.value = sampleGood;
        }
        textarea?.addEventListener("input", render);
        loadWellCalibratedBtn?.addEventListener("click", () => {
            textarea.value = sampleGood;
            render();
        });
        loadOverconfidentBtn?.addEventListener("click", () => {
            textarea.value = sampleOverconfident;
            render();
        });
        render();
    }

    global.MatchPredictorTools = {
        computePoissonMatrix,
        deVigMarket,
        evaluateCalibration
    };

    if (typeof document !== "undefined") {
        document.addEventListener("DOMContentLoaded", function () {
            initPoissonCalculator();
            initFairOddsCalculator();
            initCalibrationCalculator();
        });
    }
})(typeof window !== "undefined" ? window : globalThis);
