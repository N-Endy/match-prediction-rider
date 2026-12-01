(function () {
    const validModes = new Set(["published", "calibration", "config", "diagnostics"]);
    const tablessModes = new Set(["config", "diagnostics"]);
    const validTabs = new Set(["today", "yesterday", "3days", "7days"]);

    let currentAnalyticsMode = resolveInitialMode();
    let currentAnalyticsTab = resolveInitialTab();

    function resolveInitialMode() {
        const params = new URLSearchParams(window.location.search);
        const queryMode = (params.get("mode") || "").trim().toLowerCase();
        if (validModes.has(queryMode)) {
            return queryMode;
        }

        const hashMode = (window.location.hash || "").replace(/^#/, "").trim().toLowerCase();
        if (validModes.has(hashMode)) {
            return hashMode;
        }

        return "published";
    }

    function resolveInitialTab() {
        const params = new URLSearchParams(window.location.search);
        const queryTab = (params.get("tab") || "").trim().toLowerCase();
        if (validTabs.has(queryTab)) {
            return queryTab;
        }

        return document.querySelector("[data-analytics-default-tab]")?.dataset.analyticsDefaultTab || "7days";
    }

    function syncUrlState() {
        if (!window.history || typeof window.history.replaceState !== "function") {
            return;
        }

        const url = new URL(window.location.href);
        url.searchParams.set("mode", currentAnalyticsMode);
        if (tablessModes.has(currentAnalyticsMode)) {
            url.searchParams.delete("tab");
        } else {
            url.searchParams.set("tab", currentAnalyticsTab);
        }
        url.hash = "";
        window.history.replaceState(null, "", url.toString());
    }

    function setAnalyticsVisibility() {
        document.querySelectorAll(".mp-mode-btn[data-mode]").forEach(item => {
            item.classList.toggle("active", item.dataset.mode === currentAnalyticsMode);
        });

        document.querySelectorAll(".mp-tab-btn[data-tab]").forEach(item => {
            item.classList.toggle("active", item.dataset.tab === currentAnalyticsTab);
        });

        document.querySelectorAll(".mp-analytics-mode-view").forEach(view => {
            view.classList.toggle("active", view.id === currentAnalyticsMode + "-view");
        });

        const dateTabs = document.getElementById("analyticsDateTabs");
        if (dateTabs) {
            dateTabs.classList.toggle("mp-analytics-tabs-hidden", tablessModes.has(currentAnalyticsMode));
        }

        if (tablessModes.has(currentAnalyticsMode)) {
            return;
        }

        document.querySelectorAll(`#${currentAnalyticsMode}-view .mp-analytics-section`).forEach(section => {
            section.classList.toggle("active", section.id === `${currentAnalyticsMode}-${currentAnalyticsTab}`);
        });
    }

    function switchAnalyticsMode(button) {
        const mode = (button.dataset.mode || "").trim().toLowerCase();
        if (!mode || !validModes.has(mode)) {
            return;
        }

        currentAnalyticsMode = mode;
        setAnalyticsVisibility();
        syncUrlState();
    }

    function switchAnalyticsTab(button) {
        const tabId = (button.dataset.tab || "").trim().toLowerCase();
        if (!tabId || !validTabs.has(tabId)) {
            return;
        }

        currentAnalyticsTab = tabId;
        setAnalyticsVisibility();
        syncUrlState();
    }

    document.addEventListener("DOMContentLoaded", function () {
        document.querySelectorAll(".mp-mode-btn[data-mode]").forEach(button => {
            button.addEventListener("click", () => switchAnalyticsMode(button));
        });

        document.querySelectorAll(".mp-tab-btn[data-tab]").forEach(button => {
            button.addEventListener("click", () => switchAnalyticsTab(button));
        });

        setAnalyticsVisibility();
    });
})();
