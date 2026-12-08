(() => {
    function mk(tag, props = {}, ...kids) {
        let e = document.createElement(tag);
        for (let [k, v] of Object.entries(props)) {
            if (k == 'style') { e.style.cssText = v; } else { e[k] = v; }
        }
        for (let kid of kids) { e.append(kid); }
        return e;
    }

    class IntuitiveLLMPanel {
        constructor() {
            this.url = mk('input', { type: 'text', placeholder: 'http://localhost:1234/v1', style: 'width:100%' });
            this.key = mk('input', { type: 'password', placeholder: '(leave blank to keep the saved key)', autocomplete: 'off', style: 'width:100%' });
            this.status = mk('div', { style: 'margin-top:6px;' });
            let save = mk('button', { className: 'basic-button', textContent: 'Save' });
            let test = mk('button', { className: 'basic-button', textContent: 'Test connection' });
            let clear = mk('button', { className: 'basic-button', textContent: 'Remove saved key' });
            save.onclick = () => this.save(false);
            clear.onclick = () => this.save(true);
            test.onclick = () => this.test();
            this.root = mk('div', { id: 'intuitivellm_settings', style: 'padding:10px; margin:10px 0; border:1px solid #8888; border-radius:6px;' },
                mk('h4', { textContent: 'IntuitiveLLM (prompt enhancement)' }),
                mk('div', { textContent: 'OpenAI-compatible API base URL (including /v1):' }), this.url,
                mk('div', { textContent: 'API key (stored on the server, never sent back to the browser):', style: 'margin-top:6px' }), this.key,
                mk('div', { style: 'margin-top:8px; display:flex; gap:6px;' }, save, test, clear), this.status);
        }
        setStatus(msg, bad = false) {
            this.status.textContent = msg;
            this.status.style.color = bad ? '#e55' : '';
        }
        load() {
            genericRequest('IntuitiveLLMGetSettings', {}, data => {
                this.url.value = data.base_url || '';
                this.setStatus(data.has_key ? 'An API key is saved.' : 'No API key saved.');
            });
        }
        save(clearKey) {
            genericRequest('IntuitiveLLMSetSettings', { base_url: this.url.value, api_key: this.key.value, clear_key: clearKey }, () => {
                this.key.value = '';
                this.load();
                this.setStatus(clearKey ? 'Key removed.' : 'Saved.');
                if (typeof refreshParameterValues == 'function') { refreshParameterValues(true); }
            });
        }
        test() {
            this.setStatus('Testing...');
            genericRequest('IntuitiveLLMTestConnection', {}, data => {
                this.setStatus(`Connected. ${data.models.length} model(s) found.`);
            }, 0, e => this.setStatus(`Failed: ${e}`, true));
        }
    }

    function findUserSettingsTarget() {
        // Locate the "User Settings" tab link, then follow its href to the tab's content pane.
        let link = [...document.querySelectorAll('a, button, .nav-link')].find(e => e.textContent.trim() == 'User Settings');
        let href = link ? link.getAttribute('href') : null;
        return href && href.startsWith('#') ? document.querySelector(href) : null;
    }

    function init() {
        let panel = new IntuitiveLLMPanel();
        let attempts = 0;
        let tryMount = () => {
            let target = findUserSettingsTarget();
            if (target) {
                target.appendChild(panel.root);
                panel.load();
            }
            else if (++attempts < 20) {
                setTimeout(tryMount, 500);
            }
            else {
                // Fallback: floating button, so the settings are always reachable.
                panel.root.style.cssText += 'display:none; position:fixed; bottom:50px; left:10px; z-index:9999; width:420px; background:#222;';
                let btn = mk('button', { className: 'basic-button', textContent: 'IntuitiveLLM', style: 'position:fixed; bottom:10px; left:10px; z-index:9999;' });
                btn.onclick = () => { panel.root.style.display = panel.root.style.display == 'none' ? 'block' : 'none'; panel.load(); };
                document.body.append(panel.root, btn);
            }
        };
        tryMount();
    }

    if (document.readyState == 'loading') { document.addEventListener('DOMContentLoaded', init); }
    else { init(); }
})();