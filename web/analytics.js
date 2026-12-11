// Google Analytics (GA4) for trainpane.com: page views, downloads and outbound clicks,
// with no advertising features. A file rather than Google's inline snippet, because the
// site's Content-Security-Policy only runs same-origin scripts (render.yaml).
//
// Visitors in the EU, UK and Switzerland have to agree first: Consent Mode starts
// analytics denied in those regions, and a banner asks. The site is static, so the
// browser's time zone decides who sees the banner; Google applies the regional default
// by the visitor's real location either way. The choice is remembered per browser, and
// the privacy page's buttons change it (data-analytics="granted" | "denied").
(function () {
    var ID = "G-JRYGZPXZWC";
    var KEY = "trainpane-analytics";
    var CONSENT_REGIONS = [
        "AT", "BE", "BG", "HR", "CY", "CZ", "DK", "EE", "FI", "FR", "DE", "GR", "HU", "IE", "IT", "LV",
        "LT", "LU", "MT", "NL", "PL", "PT", "RO", "SK", "SI", "ES", "SE", "IS", "LI", "NO", "GB", "CH",
    ];

    window.dataLayer = window.dataLayer || [];
    function gtag() { window.dataLayer.push(arguments); }

    function stored() {
        try { return localStorage.getItem(KEY); } catch (e) { return null; }
    }
    function remember(choice) {
        try { localStorage.setItem(KEY, choice); } catch (e) { /* private window: asks again next visit */ }
        gtag("consent", "update", { analytics_storage: choice });
    }

    var noAds = { ad_storage: "denied", ad_user_data: "denied", ad_personalization: "denied" };
    gtag("consent", "default", Object.assign({ analytics_storage: "denied", region: CONSENT_REGIONS, wait_for_update: 500 }, noAds));
    gtag("consent", "default", Object.assign({ analytics_storage: "granted" }, noAds));
    var choice = stored();
    if (choice === "granted" || choice === "denied") gtag("consent", "update", { analytics_storage: choice });
    gtag("js", new Date());
    gtag("config", ID, { allow_google_signals: false, allow_ad_personalization_signals: false });

    var script = document.createElement("script");
    script.async = true;
    script.src = "https://www.googletagmanager.com/gtag/js?id=" + ID;
    document.head.appendChild(script);

    function needsAsking() {
        if (stored()) return false;
        var zone = "";
        try { zone = Intl.DateTimeFormat().resolvedOptions().timeZone || ""; } catch (e) { /* no zone: don't ask */ }
        return zone.indexOf("Europe/") === 0 || ["Atlantic/Canary", "Atlantic/Madeira", "Atlantic/Azores", "Atlantic/Reykjavik"].indexOf(zone) >= 0;
    }

    function banner() {
        var box = document.createElement("div");
        box.className = "consent-banner";
        box.setAttribute("role", "region");
        box.setAttribute("aria-label", "Analytics");
        var text = document.createElement("p");
        text.innerHTML = 'May we count your visit with Google Analytics? It tells us which pages people read and what they download. No ads, nothing sold. <a href="/privacy/#website-analytics">Details</a>';
        var actions = document.createElement("div");
        actions.className = "consent-actions";
        [["granted", "Allow", ""], ["denied", "No thanks", " secondary"]].forEach(function (option) {
            var button = document.createElement("button");
            button.type = "button";
            button.className = "button" + option[2];
            button.textContent = option[1];
            button.addEventListener("click", function () { remember(option[0]); box.remove(); });
            actions.appendChild(button);
        });
        box.appendChild(text);
        box.appendChild(actions);
        document.body.appendChild(box);
    }

    function wire() {
        if (needsAsking()) banner();
        var status = document.querySelector("[data-analytics-status]");
        function show() {
            if (status) status.textContent = stored() === "denied" ? "Analytics is off in this browser." : stored() === "granted" ? "Analytics is on in this browser." : "";
        }
        document.querySelectorAll("[data-analytics]").forEach(function (button) {
            button.addEventListener("click", function () {
                remember(button.getAttribute("data-analytics"));
                var open = document.querySelector(".consent-banner");
                if (open) open.remove();
                show();
            });
        });
        show();
    }

    if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", wire);
    else wire();
})();
