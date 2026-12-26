(function () {
    var key = 'waypoint-theme';
    var media = window.matchMedia ? window.matchMedia('(prefers-color-scheme: dark)') : null;

    function stored() {
        try {
            var value = localStorage.getItem(key);
            return value === 'dark' || value === 'light' ? value : 'auto';
        } catch (e) { return 'auto'; }
    }

    function currentResolved(mode) {
        return mode === 'auto' ? (media && media.matches ? 'dark' : 'light') : mode;
    }

    function apply() {
        var mode = stored();
        var root = document.documentElement;
        if (mode === 'dark') root.setAttribute('data-theme', 'dark');
        else if (mode === 'light') root.setAttribute('data-theme', 'light');
        else root.removeAttribute('data-theme');
        refreshButton();
    }

    function refreshButton() {
        var button = document.getElementById('theme-toggle');
        if (!button) return;
        var mode = stored();
        var theme = button.dataset.themeLabelTheme || 'Theme';
        var auto = button.dataset.themeLabelAuto || 'Auto';
        var dark = button.dataset.themeLabelDark || 'Dark';
        var light = button.dataset.themeLabelLight || 'Light';
        var resolved = currentResolved(mode) === 'dark' ? dark : light;
        var modeText = mode === 'auto' ? auto + ' (' + resolved + ')' : mode === 'dark' ? dark : light;
        var label = theme + ': ' + modeText;
        if (button.textContent !== label) button.textContent = label;
        button.title = button.dataset.themeTitle || 'Click to cycle theme: Auto, Dark, Light';
    }

    function cycle() {
        var mode = stored();
        var next = mode === 'auto' ? 'dark' : mode === 'dark' ? 'light' : 'auto';
        try { localStorage.setItem(key, next); } catch (e) { }
        apply();
    }

    // Delegated click stays valid when Blazor Server re-renders or replaces the sidebar button.
    document.addEventListener('click', function (event) {
        var target = event.target;
        while (target && target !== document) {
            if (target.id === 'theme-toggle') { event.preventDefault(); cycle(); return; }
            target = target.parentNode;
        }
    }, true);

    apply();
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', apply);
    if (media) {
        var changed = function () { apply(); };
        if (media.addEventListener) media.addEventListener('change', changed);
        else if (media.addListener) media.addListener(changed);
    }
    // Blazor Server may reset the prerendered button text after the circuit starts; keep the label in sync.
    window.setInterval(refreshButton, 300);
})();
