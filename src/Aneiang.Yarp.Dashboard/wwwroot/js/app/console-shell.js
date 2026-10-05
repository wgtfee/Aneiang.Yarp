        // DashboardApp - module namespace for backward compatibility
        window.DashboardApp = window.DashboardApp || { version: '2.3.0', modules: {} };
        window.DashboardApp.registerModule = function(name, module) { this.modules[name] = module; };
        function switchLocale() {
            var next = CURRENT_LOCALE === 'en-US' ? 'zh-CN' : 'en-US';
            document.cookie = 'dashboard_locale=' + next + ';path=/;max-age=' + (365*86400);
            localStorage.setItem('dashboard_locale', next);
            location.reload();
        }
        function dashboardLogout() {
            DashboardModals.showConfirm(__('layout.user.logoutConfirm'), async function() {
                try {
                    const response=await fetch('/platform/security/logout',{method:'POST',credentials:'include',signal:AbortSignal.timeout(10000)});
                    if(response.status===404) await fetch('/'+window.__dashboard.routePrefix+'/logout',{method:'POST',credentials:'include'});
                    else if(!response.ok){window.showToast('本地已退出，IAM 会话撤销未确认，请重新进入安全中心重试。','warning');}
                } catch (_) { window.showToast('退出请求未确认，请重试。','warning'); }
                finally { for(const key of ['dashboard_token','industrial_access_token','industrial_refresh_token','industrial_pkce_state','industrial_pkce_verifier','industrial_login_return_url'])localStorage.removeItem(key);window.dispatchEvent(new Event('iam-credentials-cleared'));location.href='/platform/security'; }
            });
        }
        function getJwtUsername() {
            var token = localStorage.getItem('dashboard_token');
            if (!token) return null;
            try {
                var payload = JSON.parse(atob(token.split('.')[1]));
                return payload.username || payload.sub || null;
            } catch (e) {
                return null;
            }
        }

        function toggleMobileSidebar(forceState) {
            var sidebar = document.getElementById('sidebar');
            var overlay = document.getElementById('sidebar-overlay');
            var btn = document.getElementById('hamburger-btn');
            if (!sidebar) return;
            var isOpen = sidebar.classList.contains('open');
            var newState = typeof forceState === 'boolean' ? forceState : !isOpen;
            if (newState) {
                sidebar.classList.add('open');
                overlay.classList.add('active');
                btn && btn.classList.add('active');
                if(btn)btn.setAttribute('aria-expanded','true');
                sidebar.inert=false;sidebar.removeAttribute('aria-hidden');
                if(innerWidth<=768){document.body.style.overflow='hidden';sidebar.querySelector('button,a')?.focus();}
            } else {
                sidebar.classList.remove('open');
                overlay.classList.remove('active');
                btn && btn.classList.remove('active');
                if(btn)btn.setAttribute('aria-expanded','false');
                document.body.style.overflow='';sidebar.inert=innerWidth<=768;
                if(innerWidth<=768){sidebar.setAttribute('aria-hidden','true');btn?.focus();}else sidebar.removeAttribute('aria-hidden');
            }
        }

        window.showToast = function(message,type,duration) { return window.DashboardModals?.showToast(message,type,duration); };
        window.hideToast = function(closeBtn) {
            if (!closeBtn) return;
            var item = closeBtn.closest('.toast-item');
            if (!item || item.classList.contains('hiding')) return;
            item.classList.add('hiding');
            setTimeout(function() { item.remove(); }, 300);
        };

        window.animateValue = function(el, start, end, duration, suffix) {
            suffix = suffix || '';
            if (matchMedia('(prefers-reduced-motion: reduce)').matches) { el.textContent=end+suffix;return; }
            if (start === end) { el.textContent = end + suffix; return; }
            var range = end - start;
            var startTime = null;
            function step(timestamp) {
                if (!startTime) startTime = timestamp;
                var progress = Math.min((timestamp - startTime) / duration, 1);
                var eased = 1 - Math.pow(1 - progress, 3); // easeOutCubic
                var current = Math.round(start + range * eased);
                el.textContent = current + suffix;
                if (progress < 1) requestAnimationFrame(step);
            }
            requestAnimationFrame(step);
        };

        document.addEventListener('DOMContentLoaded', function() {
            // i18n
            document.querySelectorAll('[data-i18n]').forEach(function(el) {
                var key = el.getAttribute('data-i18n');
                if (key && I18N[key]) el.textContent = I18N[key];
            });
            document.querySelectorAll('[data-i18n-placeholder]').forEach(function(el) {
                var key = el.getAttribute('data-i18n-placeholder');
                if (key && I18N[key]) el.placeholder = I18N[key];
            });
            document.querySelectorAll('[data-i18n-title]').forEach(function(el) {
                var key = el.getAttribute('data-i18n-title');
                if (key && I18N[key]) el.title = I18N[key];
            });
            document.querySelectorAll('[data-i18n-aria-label]').forEach(function(el) {
                var key = el.getAttribute('data-i18n-aria-label');
                if (key && I18N[key]) el.setAttribute('aria-label', I18N[key]);
            });
            // Show username in sidebar
            var username = getJwtUsername();
            var usernameEl = document.getElementById('sidebar-username');
            if (usernameEl && username) {
                usernameEl.textContent = username;
            }

            // Initialize submenu toggles
            document.querySelectorAll('[data-toggle="submenu"]').forEach(function(toggle) {
                toggle.addEventListener('click', function(e) {
                    e.preventDefault();
                    e.stopPropagation();
                    var isExpanded = this.classList.contains('expanded');
                    var submenu = this.nextElementSibling;

                    if (isExpanded) {
                        this.classList.remove('expanded');
                        if (submenu && submenu.classList.contains('nav-submenu')) {
                            submenu.classList.remove('expanded');
                        }
                    } else {
                        this.classList.add('expanded');
                        if (submenu && submenu.classList.contains('nav-submenu')) {
                            submenu.classList.add('expanded');
                        }
                    }
                });
            });

            // Initialize group collapse/expand toggles
            document.querySelectorAll('[data-toggle="collapse"]').forEach(function(header) {
                header.addEventListener('click', function(e) {
                    e.preventDefault();
                    e.stopPropagation();
                    var collapse = this.nextElementSibling;
                    if (!collapse || !collapse.classList.contains('nav-collapse')) return;

                    var isExpanded = this.classList.contains('expanded');
                    this.setAttribute('aria-expanded',String(!isExpanded));
                    if (isExpanded) {
                        this.classList.remove('expanded');
                        collapse.classList.remove('expanded');
                    } else {
                        this.classList.add('expanded');
                        collapse.classList.add('expanded');
                    }
                });
            });

            // Close mobile sidebar on nav link click
            document.querySelectorAll('#sidebar .nav-link[data-page]').forEach(function(link) {
                link.addEventListener('click', function() {
                    if (window.innerWidth <= 768) {
                        toggleMobileSidebar(false);
                    }
                });
            });
        });

window.addEventListener('keydown',function(event){
    var sidebar=document.getElementById('sidebar');if(!sidebar||innerWidth>768||!sidebar.classList.contains('open'))return;
    if(event.key==='Escape'){event.preventDefault();toggleMobileSidebar(false);}
    if(event.key==='Tab'){
        var items=[...sidebar.querySelectorAll('a[href],button:not([disabled])')].filter(el=>el.getClientRects().length&&getComputedStyle(el).visibility!=='hidden');
        if(!items.length)return;
        if(event.shiftKey&&document.activeElement===items[0]){event.preventDefault();items.at(-1).focus();}
        else if(!event.shiftKey&&document.activeElement===items.at(-1)){event.preventDefault();items[0].focus();}
    }
});
window.addEventListener('resize',function(){var sidebar=document.getElementById('sidebar');if(sidebar&&!sidebar.classList.contains('open')){sidebar.inert=innerWidth<=768;if(innerWidth>768)sidebar.removeAttribute('aria-hidden');}});
document.addEventListener('DOMContentLoaded',function(){var sidebar=document.getElementById('sidebar');if(sidebar&&innerWidth<=768&&!sidebar.classList.contains('open'))sidebar.inert=true;});
