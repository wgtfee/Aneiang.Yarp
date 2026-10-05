/**
 * Dashboard Health Check Module - Cluster health status viewer
 */
(function() {
    'use strict';

    var HealthCheckModule = {
        name: 'healthcheck',
        initialized: false,

        init: async function() {
            if (this.initialized) return;
            this.scope = window.DashboardLifecycle.scope();
            this.setupEvents();
            this.initialized = true;
            this.scope.later(function() { HealthCheckModule.loadHealthStatus(); }, 0);
        },

        loadHealthStatus: function() {
            const container = window.DashboardDOM.safe('#health-content');
            if (!container) return Promise.resolve(false);
            return this.scope.read('health', options => Promise.all([
                window.DashboardApi.endpoints.getHealthCheckStatus(options),
                window.DashboardApi.endpoints.getClusterHealthConfigs(options)
            ]), data => {
                if (!Array.isArray(data[0]) || !Array.isArray(data[1])) throw new Error(__('api.emptyResponse'));
                this.renderHealthStatus(data[0], data[1], container);
            }, container, () => this.loadHealthStatus());
        },

        destroy: function() { this.scope?.destroy(); this.initialized = false; },

        renderHealthStatus: function(statusList, configList, container) {
            window.DashboardDOM.clear(container);

            if (!statusList || statusList.length === 0) {
                container.innerHTML =
                    '<div class="text-center py-5">' +
                        '<i class="bi bi-heart-pulse text-muted" style="font-size:48px;"></i>' +
                        '<p class="text-muted mt-3">' + __('health.noData') + '</p>' +
                        '<p class="text-muted small">' + __('health.noDataHelp') + '</p>' +
                    '</div>';
                return;
            }

            var configMap = {};
            if (configList && configList.forEach) {
                configList.forEach(function(c) { configMap[c.clusterId] = c; });
            }

            // Summary cards
            var healthyCount = 0, unhealthyCount = 0, unknownCount = 0;
            statusList.forEach(function(s) {
                var hc = s.healthCheck;
                if (hc?.active?.enabled || hc?.passive?.enabled) healthyCount++;
                // Runtime health comes from YARP destination state, never from monitoring configuration.
                var runtime = s.runtime || [];
                if (!runtime.length) { unknownCount += s.destinationCount || 0; return; }
                runtime.forEach(function(destination) {
                    var states = [];
                    if (hc?.active?.enabled) states.push(destination.active);
                    if (hc?.passive?.enabled) states.push(destination.passive);
                    if (states.includes('Unhealthy')) unhealthyCount++;
                    else if (!states.length || states.some(state => state !== 'Healthy')) unknownCount++;
                });
            });

            var html = '';
            html += '<div class="row g-3 mb-4">';
            html += '<div class="col-md-4"><div class="stat-mini-card"><div class="stat-mini-value" style="color:#047857">' + healthyCount + '</div><div class="stat-mini-label">' + __('health.monitoring') + '</div></div></div>';
            html += '<div class="col-md-4"><div class="stat-mini-card"><div class="stat-mini-value" style="color:#ef4444">' + unhealthyCount + '</div><div class="stat-mini-label">' + __('health.runtimeUnhealthy') + '</div></div></div>';
            html += '<div class="col-md-4"><div class="stat-mini-card"><div class="stat-mini-value" style="color:#596579">' + unknownCount + '</div><div class="stat-mini-label">' + __('health.runtimeUnknown') + '</div></div></div>';
            html += '</div>';

            // Cluster list
            html += '<div class="table-responsive"><table class="table table-hover mb-0">';
            html += '<thead><tr>';
            html += '<th>' + __('health.cluster') + '</th>';
            html += '<th>' + __('health.destinations') + '</th>';
            html += '<th>' + __('health.activeCheck') + '</th>';
            html += '<th>' + __('health.passiveCheck') + '</th>';
            html += '<th>' + __('health.status') + '</th>';
            html += '</tr></thead><tbody>';

            statusList.forEach(function(s) {
                var hc = s.healthCheck;
                var activeEnabled = hc && hc.active && hc.active.enabled;
                var passiveEnabled = hc && hc.passive && hc.passive.enabled;
                var isMonitored = activeEnabled || passiveEnabled;

                var statusBadge = isMonitored
                    ? '<span class="badge bg-success"><i class="bi bi-check-circle-fill me-1"></i>' + __('health.enabled') + '</span>'
                    : '<span class="badge bg-secondary"><i class="bi bi-dash-circle me-1"></i>' + __('health.disabled') + '</span>';

                var activeDetail = '-';
                if (hc && hc.active) {
                    activeDetail = (hc.active.enabled ? '<span class="badge bg-success me-1">' + __('health.on') + '</span>' : '<span class="badge bg-secondary me-1">' + __('health.off') + '</span>');
                    if (hc.active.enabled) {
                        var parts = [];
                        if (hc.active.path) parts.push(hc.active.path);
                        if (hc.active.interval) parts.push(hc.active.interval);
                        if (hc.active.timeout) parts.push(__('health.timeout') + ': ' + hc.active.timeout);
                        if (hc.active.policy) parts.push(hc.active.policy);
                        activeDetail += '<small class="text-muted d-block mt-1">' + window.DashboardUtils.escapeHtml(parts.join(' · ')) + '</small>';
                    }
                }

                var passiveDetail = '-';
                if (hc && hc.passive) {
                    passiveDetail = (hc.passive.enabled ? '<span class="badge bg-success me-1">' + __('health.on') + '</span>' : '<span class="badge bg-secondary me-1">' + __('health.off') + '</span>');
                    if (hc.passive.enabled) {
                        var pParts = [];
                        if (hc.passive.policy) pParts.push(hc.passive.policy);
                        if (hc.passive.reactivationPeriod) pParts.push(__('health.reactivation') + ': ' + hc.passive.reactivationPeriod);
                        passiveDetail += '<small class="text-muted d-block mt-1">' + window.DashboardUtils.escapeHtml(pParts.join(' · ')) + '</small>';
                    }
                }

                html += '<tr class="cluster-row health-' + (isMonitored ? 'monitored' : 'unknown') + '">';
                html += '<td><strong>' + window.DashboardUtils.escapeHtml(s.clusterId) + '</strong></td>';
                html += '<td>' + (s.destinationCount || 0) + '</td>';
                html += '<td>' + activeDetail + '</td>';
                html += '<td>' + passiveDetail + '</td>';
                html += '<td>' + statusBadge + '</td>';
                html += '</tr>';
            });

            html += '</tbody></table></div>';

            container.innerHTML = html;
        },

        setupEvents: function() {
            this.scope.on(document, 'dashboard:shortcut:refresh', function() { HealthCheckModule.loadHealthStatus(); });
            this.scope.on(document, 'dashboard:localeChange', function() { HealthCheckModule.loadHealthStatus(); });
        }
    };

    if (window.DashboardApp) {
        window.DashboardApp.registerModule('healthcheck', HealthCheckModule);
    }
    window.HealthCheckModule = HealthCheckModule;
})();
