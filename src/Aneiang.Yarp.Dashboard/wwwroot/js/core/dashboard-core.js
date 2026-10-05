/**
 * Dashboard Core - Minimal core for multi-page architecture
 * Tab switching is now handled by server-side routing (individual pages)
 */
(function() {
    'use strict';

    let _initialized = false;

    window.DashboardCore = window.DashboardCore || {};

    window.DashboardApp = window.DashboardApp || {
        modules: {},

        registerModule: function(name, module) {
            this.modules[name] = module;
        },

        navigateTo: function(page) {
            var basePath = (window.__dashboard && window.__dashboard.basePath) || '';
            window.location.href = basePath + '/' + page;
        }
    };

    window.DashboardCore.init = function() {
        if (_initialized) return;
        _initialized = true;

        // Set page identifier on body for CSS targeting
        var currentPage = window.__dashboard?.currentPage || 'overview';
        document.body.setAttribute('data-page', currentPage);
    };

    // Each page module owns its listeners, timers and latest reads. No late response may repaint a destroyed page.
    const scopes = new Set();
    let statusSequence = 0;
    window.DashboardLifecycle = {
        scope: function() {
            const listeners = [], timers = new Set(), frames = new Set(), jobs = new Map(), statuses = new Map();
            let active = true;
            const scope = {
                on: function(target, event, callback, options) {
                    target.addEventListener(event, callback, options);
                    listeners.push(() => target.removeEventListener(event, callback, options));
                },
                later: function(callback, delay) {
                    const id = setTimeout(() => { timers.delete(id); if (active) callback(); }, delay);
                    timers.add(id); return id;
                },
                frame: function(callback) {
                    const id = requestAnimationFrame(() => { frames.delete(id); if (active) callback(); });
                    frames.add(id); return id;
                },
                every: function(callback, delay) {
                    let pending = false;
                    const id = setInterval(async () => {
                        if (!active || document.hidden || pending) return;
                        pending = true;
                        try { await callback(); } finally { pending = false; }
                    }, delay);
                    timers.add(id); return id;
                },
                read: async function(key, fetcher, apply, container, retry) {
                    if (!active) return false;
                    jobs.get(key)?.abort();
                    const controller = new AbortController(); jobs.set(key, controller);
                    container?.setAttribute('aria-busy', 'true');
                    try {
                        const value = await fetcher({ signal: controller.signal });
                        if (!active || controller.signal.aborted) return false;
                        if (value == null) throw new Error(__('api.emptyResponse'));
                        apply(value);
                        scope.status(container, null);
                        return true;
                    } catch (error) {
                        if (!active || controller.signal.aborted) return false;
                        scope.status(container, error, retry);
                        return false;
                    } finally {
                        if (jobs.get(key) === controller) {
                            jobs.delete(key); container?.removeAttribute('aria-busy');
                        }
                    }
                },
                status: function(container, error, retry) {
                    if (!container || !active) return;
                    const id = (container.id || 'page-' + (++statusSequence)) + '-request-status';
                    let status = statuses.get(container);
                    if (!error) { status?.remove(); statuses.delete(container); return; }
                    if (!status) {
                        status = document.createElement('div'); status.id = id;
                        status.className = 'alert alert-warning d-flex align-items-center gap-2';
                        status.setAttribute('role', 'status'); container.before(status); statuses.set(container, status);
                    }
                    status.replaceChildren();
                    const text = document.createElement('span');
                    text.textContent = (error.status === 403 ? __('api.forbidden') : __('api.refreshFailed'))
                        + (error.traceId ? ' · TraceId: ' + error.traceId : '');
                    status.append(text);
                    if (retry && error.status !== 403) {
                        const button = document.createElement('button'); button.type = 'button';
                        button.className = 'btn btn-sm btn-outline-primary'; button.textContent = __('api.retry');
                        button.addEventListener('click', retry); status.append(button);
                    }
                },
                destroy: function() {
                    active = false; listeners.forEach(remove => remove());
                    timers.forEach(id => { clearTimeout(id); clearInterval(id); });
                    frames.forEach(id => cancelAnimationFrame(id));
                    jobs.forEach(controller => controller.abort()); statuses.forEach(status => status.remove());
                    scopes.delete(scope);
                }
            };
            scopes.add(scope); return scope;
        },
        applyCapabilities: function(root) {
            if (window.__dashboard?.canEdit !== false) return;
            (root || document).querySelectorAll('[data-gateway-edit]').forEach(control => {
                control.disabled = true; control.setAttribute('aria-disabled', 'true');
                control.title = __('api.readOnly');
            });
        }
    };
    document.addEventListener('dashboard:ready', () => window.DashboardLifecycle.applyCapabilities());
    window.addEventListener('pagehide', () => {
        Object.values(window.DashboardApp.modules).forEach(module => module.destroy?.());
        Array.from(scopes).forEach(scope => scope.destroy());
        window.DashboardEvents?.cleanup();
    });
    // A bfcache page has already disposed its resources. Recreate it through the normal server entry.
    window.addEventListener('pageshow', event => { if (event.persisted) window.location.reload(); });

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', function() {
            if (window.DashboardCore) {
                window.DashboardCore.init();
            }
        });
    } else {
        if (window.DashboardCore) {
            window.DashboardCore.init();
        }
    }

})();
