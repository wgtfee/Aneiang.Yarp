/**
 * Dashboard Stats Page Module
 * Unified stats page with time range selector and Chart.js charts
 */
(function() {
    'use strict';

    const StatsPageModule = {
        name: 'stats-page',
        initialized: false,
        qpsChart: null,
        latencyChart: null,
        errorChart: null,
        statusChart: null,
        currentRange: 60, // minutes
        refreshInterval: null,

        init: function() {
            if (this.initialized) return;
            this.scope = window.DashboardLifecycle.scope();
            this.setupEvents();
            this.initialized = true;
            this.scope.later(function() { StatsPageModule.loadAll(); }, 0);
            this.startAutoRefresh();
        },

        setupEvents: function() {
            // Time range buttons
            document.querySelectorAll('input[name="timeRange"]').forEach(radio => {
                this.scope.on(radio, 'change', (e) => {
                    this.currentRange = parseInt(e.target.value);
                    this.loadTrafficData();
                });
            });

            // Refresh button
            const refreshBtn = document.getElementById('stats-refresh-btn');
            if (refreshBtn) {
                this.scope.on(refreshBtn, 'click', () => {
                    this.loadAll();
                });
            }
        },

        loadAll: async function() {
            const container = document.getElementById('stats-page') || document.querySelector('main');
            const stats = this.scope.read('stats', options => DashboardApi.endpoints.getStatsExact(options), data => {
                const setEl = (id, value) => { const el = document.getElementById(id); if (el) el.textContent = value; };
                setEl('stat-total-requests', DashboardUtils.formatStatsCount(data.totalRequests ?? 0, true));
                setEl('stat-success-rate', window.DashboardI18n.formatNumber(data.successRate ?? 0) + '%');
                setEl('stat-avg-latency', (data.avgLatency ?? 0) + 'ms');
                setEl('stat-rpm', data.requestsPerMin ?? 0);
                this.renderLatencyChart(data); this.renderStatusChart(data);
                this.renderTopRoutes(data.topRoutes || [], data.totalRequests || 0);
                this.renderTopClusters(data.topClusters || [], data.totalRequests || 0);
            }, document.getElementById('stats-last-updated') || container, () => this.loadAll());
            const traffic = this.loadTrafficData();
            const results = await Promise.all([stats, traffic]);
            // This timestamp describes a complete successful refresh, never an attempted or partial one.
            if (results.every(Boolean) && this.initialized) {
                const el = document.getElementById('stats-last-updated');
                if (el) el.textContent = __('stats.updatedAt') + ' ' + window.DashboardI18n.formatDate(new Date());
            }
            return results.every(Boolean);
        },

        loadTrafficData: function() {
            const range = this.currentRange;
            return this.scope.read('traffic', options => DashboardApi.endpoints.getTrafficData(range, options), data => {
                this.renderQpsChart(data); this.renderErrorChart(data);
            }, document.getElementById('qps-chart')?.parentElement, () => this.loadTrafficData());
        },

        startAutoRefresh: function() {
            this.stopAutoRefresh();
            this.refreshInterval = this.scope.every(() => {
                return this.loadAll();
            }, 60000);
        },

        stopAutoRefresh: function() {
            if (this.refreshInterval) {
                clearInterval(this.refreshInterval);
                this.refreshInterval = null;
            }
        },

        setChart: function(key, canvas, type, labels, values, createConfig, exactCounts) {
            const chart = this[key];
            if (chart?.canvas === canvas && chart.config?.type === type && chart.data?.datasets?.length === 1 &&
                    typeof chart.update === 'function') {
                // Refresh previously created a clean chart, so don't retain hover or hidden pie slices.
                chart.stop();
                chart.setActiveElements([]);
                chart.tooltip?.setActiveElements([], { x: 0, y: 0 });
                if (type === 'doughnut') {
                    labels.forEach((_, index) => {
                        if (!chart.getDataVisibility(index)) chart.toggleDataVisibility(index);
                    });
                }
                chart.data.labels = labels;
                chart.data.datasets[0].data = values;
                if (exactCounts) chart.data.datasets[0].exactCounts = exactCounts;
                chart.update();
                return;
            }

            this.destroyChart(key);
            this[key] = new Chart(canvas, createConfig());
        },

        destroyChart: function(key) {
            const chart = this[key];
            this[key] = null;
            chart?.destroy();
        },

        renderQpsChart: function(data) {
            const ctx = document.getElementById('qps-chart');
            if (!ctx) return;
            ctx.hidden = false; ctx.parentElement.querySelector('[data-chart-empty]')?.remove();

            if (!data || !data.labels || data.labels.length === 0) {
                this.destroyChart('qpsChart');
                this.chartEmpty(ctx, __('stats.noTraffic'));
                return;
            }

            const labels = this.formatLabels(data.labels);
            const values = data.qps || [];
            this.setChart('qpsChart', ctx, 'line', labels, values, () => ({
                type: 'line',
                data: {
                    labels,
                    datasets: [{
                        label: 'QPS',
                        data: values,
                        borderColor: '#6366f1',
                        backgroundColor: 'rgba(99, 102, 241, 0.08)',
                        fill: true,
                        tension: 0.4,
                        pointRadius: 0,
                        pointHoverRadius: 5,
                        borderWidth: 2
                    }]
                },
                options: {
                    responsive: true,
                    maintainAspectRatio: false,
                    interaction: { mode: 'index', intersect: false },
                    plugins: {
                        legend: { display: false },
                        tooltip: {
                            backgroundColor: 'rgba(0,0,0,0.75)',
                            titleFont: { size: 11 },
                            bodyFont: { size: 11 },
                            padding: 8,
                            callbacks: {
                                label: ctx => ' QPS: ' + (ctx.parsed.y || 0).toFixed(1)
                            }
                        }
                    },
                    scales: {
                        x: {
                            grid: { display: false },
                            ticks: {
                                maxTicksLimit: 8,
                                font: { size: 10 },
                                color: '#596579',
                                maxRotation: 0
                            }
                        },
                        y: {
                            beginAtZero: true,
                            grid: { color: 'rgba(0,0,0,0.05)' },
                            ticks: { font: { size: 10 }, color: '#596579' }
                        }
                    }
                }
            }));
        },

        renderLatencyChart: function(data) {
            const ctx = document.getElementById('latency-chart');
            if (!ctx) return;
            ctx.hidden = false; ctx.parentElement.querySelector('[data-chart-empty]')?.remove();

            const p50 = data.p50 || 0;
            const p90 = data.p90 || 0;
            const p99 = data.p99 || 0;

            if (p50 === 0 && p90 === 0 && p99 === 0) {
                this.destroyChart('latencyChart');
                this.chartEmpty(ctx, __('stats.noLatency'));
                return;
            }

            const labels = ['P50', 'P90', 'P99'];
            const values = [p50, p90, p99];
            this.setChart('latencyChart', ctx, 'bar', labels, values, () => ({
                type: 'bar',
                data: {
                    labels,
                    datasets: [{
                        label: '\u5ef6\u8fdf (ms)',
                        data: values,
                        backgroundColor: ['rgba(34,197,94,0.7)', 'rgba(245,158,11,0.7)', 'rgba(239,68,68,0.7)'],
                        borderColor: ['#22c55e', '#f59e0b', '#ef4444'],
                        borderWidth: 1,
                        borderRadius: 6,
                        barThickness: 50
                    }]
                },
                options: {
                    responsive: true,
                    maintainAspectRatio: false,
                    plugins: {
                        legend: { display: false },
                        tooltip: {
                            backgroundColor: 'rgba(0,0,0,0.75)',
                            callbacks: {
                                label: ctx => ' ' + ctx.parsed.y + ' ms'
                            }
                        }
                    },
                    scales: {
                        x: {
                            grid: { display: false },
                            ticks: { font: { size: 11 }, color: '#6b7280' }
                        },
                        y: {
                            beginAtZero: true,
                            grid: { color: 'rgba(0,0,0,0.05)' },
                            ticks: {
                                font: { size: 10 },
                                color: '#596579',
                                callback: v => v + ' ms'
                            }
                        }
                    }
                }
            }));
        },

        renderErrorChart: function(data) {
            const ctx = document.getElementById('error-chart');
            if (!ctx) return;
            ctx.hidden = false; ctx.parentElement.querySelector('[data-chart-empty]')?.remove();

            if (!data || !data.labels || data.labels.length === 0) {
                this.destroyChart('errorChart');
                this.chartEmpty(ctx, __('stats.noErrors'));
                return;
            }

            const qps = data.qps || [];
            const errors = data.errors || [];
            const errorRates = qps.map((q, i) => {
                if (q === 0) return 0;
                return parseFloat(((errors[i] || 0) / q * 100).toFixed(2));
            });

            // Update error rate badge
            const badge = document.getElementById('error-rate-badge');
            if (badge) {
                const avgErr = errorRates.length
                    ? (errorRates.reduce((a, b) => a + b, 0) / errorRates.length).toFixed(2)
                    : 0;
                badge.textContent = avgErr + '%';
                badge.style.display = 'inline-block';
                badge.className = avgErr > 5 ? 'badge bg-danger small' : avgErr > 1 ? 'badge bg-warning small' : 'badge bg-success small';
            }

            const labels = this.formatLabels(data.labels);
            const values = errorRates;
            this.setChart('errorChart', ctx, 'line', labels, values, () => ({
                type: 'line',
                data: {
                    labels,
                    datasets: [{
                        label: '\u9519\u8bef\u7387 (%)',
                        data: values,
                        borderColor: '#ef4444',
                        backgroundColor: 'rgba(239,68,68,0.06)',
                        fill: true,
                        tension: 0.4,
                        pointRadius: 0,
                        borderWidth: 2
                    }]
                },
                options: {
                    responsive: true,
                    maintainAspectRatio: false,
                    interaction: { mode: 'index', intersect: false },
                    plugins: {
                        legend: { display: false },
                        tooltip: {
                            backgroundColor: 'rgba(0,0,0,0.75)',
                            callbacks: {
                                label: ctx => ' ' + (ctx.parsed.y || 0).toFixed(2) + '%'
                            }
                        }
                    },
                    scales: {
                        x: {
                            grid: { display: false },
                            ticks: {
                                maxTicksLimit: 8,
                                font: { size: 10 },
                                color: '#596579',
                                maxRotation: 0
                            }
                        },
                        y: {
                            beginAtZero: true,
                            max: 100,
                            grid: { color: 'rgba(0,0,0,0.05)' },
                            ticks: {
                                font: { size: 10 },
                                color: '#596579',
                                callback: v => v + '%'
                            }
                        }
                    }
                }
            }));
        },

        renderStatusChart: function(data) {
            const ctx = document.getElementById('status-chart');
            if (!ctx) return;
            ctx.hidden = false; ctx.parentElement.querySelector('[data-chart-empty]')?.remove();

            const codes = data.statusCodes || [];
            if (!codes.length) {
                this.destroyChart('statusChart');
                this.chartEmpty(ctx, __('stats.noStatusCodes'));
                return;
            }

            let count2xx = 0n, count3xx = 0n, count4xx = 0n, count5xx = 0n;
            for (const item of codes) {
                const code = item.code || 0;
                const count = DashboardUtils.statsCount(item.count);
                if (count === null) {
                    this.destroyChart('statusChart');
                    this.chartEmpty(ctx, __('stats.noStatusCodes'));
                    return;
                }
                if (code >= 200 && code < 300) count2xx += count;
                else if (code >= 300 && code < 400) count3xx += count;
                else if (code >= 400 && code < 500) count4xx += count;
                else if (code >= 500) count5xx += count;
            }

            const total = count2xx + count3xx + count4xx + count5xx;
            if (total === 0n) {
                this.destroyChart('statusChart');
                this.chartEmpty(ctx, __('stats.noStatusCodes'));
                return;
            }

            const labels = ['2xx \u6210\u529f', '3xx \u91cd\u5b9a\u5411', '4xx \u5ba2\u6237\u7aef\u9519\u8bef', '5xx \u670d\u52a1\u7aef\u9519\u8bef'];
            const exactCounts = [count2xx, count3xx, count4xx, count5xx].map(value => value.toString());
            const values = exactCounts.map(Number); // Chart geometry only; labels below use exactCounts.
            this.setChart('statusChart', ctx, 'doughnut', labels, values, () => ({
                type: 'doughnut',
                data: {
                    labels,
                    datasets: [{
                        data: values,
                        exactCounts,
                        backgroundColor: ['#22c55e', '#3b82f6', '#f59e0b', '#ef4444'],
                        borderWidth: 0,
                        hoverOffset: 6
                    }]
                },
                options: {
                    responsive: true,
                    maintainAspectRatio: false,
                    cutout: '65%',
                    plugins: {
                        legend: {
                            position: 'bottom',
                            labels: {
                                boxWidth: 10,
                                padding: 10,
                                font: { size: 11 },
                                color: '#6b7280',
                                generateLabels: (chart) => {
                                    const d = chart.data;
                                    return d.labels.map((label, i) => ({
                                        text: label + ' ' + DashboardUtils.formatStatsCount(d.datasets[0].exactCounts[i], true),
                                        fillStyle: d.datasets[0].backgroundColor[i],
                                        hidden: false,
                                        index: i
                                    }));
                                }
                            }
                        },
                        tooltip: {
                            backgroundColor: 'rgba(0,0,0,0.75)',
                            callbacks: {
                                label: ctx => {
                                    const counts = ctx.dataset.exactCounts;
                                    const val = counts[ctx.dataIndex];
                                    const total = counts.reduce((sum, count) => sum + BigInt(count), 0n);
                                    const pct = DashboardUtils.statsPercent(val, total).toFixed(1);
                                    return ' ' + DashboardUtils.formatStatsCount(val, true) + ' (' + pct + '%)';
                                }
                            }
                        }
                    }
                }
            }), exactCounts);
        },

        renderTopRoutes: function(routes, total) {
            const container = document.getElementById('top-routes-list');
            const countBadge = document.getElementById('top-routes-count');
            if (!container) return;
            if (countBadge) countBadge.textContent = routes.length + ' ' + __('stats.routesUnit');

            if (!routes.length) {
                container.innerHTML = '<div class="text-center text-muted py-4 small">' + __('stats.noRoutes') + '</div>';
                return;
            }

            const maxCount = routes[0].count || 1;
            container.innerHTML = routes.slice(0, 10).map((r, i) => {
                const name = (r.name || r.route || 'unknown');
                const pct = DashboardUtils.statsPercent(r.count, total).toFixed(1);
                const barPct = DashboardUtils.statsPercent(r.count, maxCount).toFixed(0);
                const rankClass = i === 0 ? 'top-1' : i === 1 ? 'top-2' : i === 2 ? 'top-3' : '';
                return `<div class="stats-list-row">
                    <div class="stats-list-rank ${rankClass}">${i + 1}</div>
                    <div class="stats-list-name" title="${this.escHtml(name)}">${this.escHtml(name)}</div>
                    <div class="stats-list-bar-wrap"><div class="stats-list-bar" style="width:${barPct}%"></div></div>
                    <div class="stats-list-value">${DashboardUtils.formatStatsCount(r.count, true)}<br><span style="font-size:9px;color:#596579">${pct}%</span></div>
                </div>`;
            }).join('');
        },

        renderTopClusters: function(clusters, total) {
            const container = document.getElementById('top-clusters-list');
            const countBadge = document.getElementById('top-clusters-count');
            if (!container) return;
            if (countBadge) countBadge.textContent = clusters.length + ' ' + __('stats.clustersUnit');

            if (!clusters.length) {
                container.innerHTML = '<div class="text-center text-muted py-4 small">' + __('stats.noClusters') + '</div>';
                return;
            }

            const maxCount = clusters[0].count || 1;
            container.innerHTML = clusters.slice(0, 10).map((c, i) => {
                const name = (c.name || c.cluster || 'unknown');
                const pct = DashboardUtils.statsPercent(c.count, total).toFixed(1);
                const barPct = DashboardUtils.statsPercent(c.count, maxCount).toFixed(0);
                const rankClass = i === 0 ? 'top-1' : i === 1 ? 'top-2' : i === 2 ? 'top-3' : '';
                return `<div class="stats-list-row">
                    <div class="stats-list-rank ${rankClass}">${i + 1}</div>
                    <div class="stats-list-name" title="${this.escHtml(name)}">${this.escHtml(name)}</div>
                    <div class="stats-list-bar-wrap"><div class="stats-list-bar" style="width:${barPct}%;background:#06b6d4"></div></div>
                    <div class="stats-list-value">${DashboardUtils.formatStatsCount(c.count, true)}<br><span style="font-size:9px;color:#596579">${pct}%</span></div>
                </div>`;
            }).join('');
        },

        escHtml: function(str) {
            const div = document.createElement('div');
            div.textContent = str;
            return div.innerHTML;
        },

        formatLabels: function(labels) {
            if (!labels || !labels.length) return [];
            if (typeof labels[0] === 'string' && labels[0].includes('T')) {
                return labels.map(l => {
                    try {
                        const d = new Date(l);
                        return d.toLocaleTimeString(window.DashboardI18n.getLocale(), { hour: '2-digit', minute: '2-digit', hour12: false });
                    } catch { return l; }
                });
            }
            if (typeof labels[0] === 'number') {
                const now = new Date();
                return labels.map(m => {
                    const d = new Date(now.getTime() - m * 60000);
                    return d.toLocaleTimeString(window.DashboardI18n.getLocale(), { hour: '2-digit', minute: '2-digit', hour12: false });
                }).reverse();
            }
            return labels;
        },

        _fmtTime: function(date) {
            if (!date) return '-';
            const now = new Date();
            const diff = Math.floor((now - date) / 1000);
            if (diff < 5) return __('index.time.justNow');
            if (diff < 60) return diff + 's';
            if (diff < 3600) return Math.floor(diff / 60) + 'm';
            if (diff < 86400) return Math.floor(diff / 3600) + 'h';
            return date.toLocaleString(window.DashboardI18n.getLocale(), { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
        },

        chartEmpty: function(canvas, message) {
            canvas.hidden = true;
            const empty = document.createElement('div'); empty.dataset.chartEmpty = 'true';
            empty.className = 'text-center text-muted py-5'; empty.textContent = message;
            canvas.after(empty);
        },

        destroy: function() {
            this.stopAutoRefresh();
            this.scope?.destroy();
            this.initialized = false;
            ['qpsChart', 'latencyChart', 'errorChart', 'statusChart'].forEach(key => this.destroyChart(key));
        }
    };

    window.DashboardApp.registerModule('stats-page', StatsPageModule);
    window.StatsPageModule = StatsPageModule;
})();
