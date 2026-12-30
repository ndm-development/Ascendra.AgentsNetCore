window.ascendraCharts = {
  // Plotly pesa varios megabytes y sólo hace falta en las dos vistas analíticas
  // de agentes. Cargarlo al pintar la primera gráfica deja que Referencias,
  // WhatsApp y la consola de Equipo queden listos de inmediato.
  ensurePlotly: () => {
    if (window.Plotly) return Promise.resolve(window.Plotly);
    if (window.__ascendraPlotlyPromise) return window.__ascendraPlotlyPromise;
    window.__ascendraPlotlyPromise = new Promise((resolve, reject) => {
      const script = document.createElement('script');
      script.src = 'https://cdn.plot.ly/plotly-2.35.2.min.js';
      script.async = true;
      script.onload = () => window.Plotly ? resolve(window.Plotly) : reject(new Error('Plotly no se cargó.'));
      script.onerror = () => reject(new Error('No se pudo cargar Plotly.'));
      document.head.appendChild(script);
    });
    return window.__ascendraPlotlyPromise;
  },
  render: (id, data, layout, config, dotNetReference) => {
    const target = document.getElementById(id);
    if (!target) return Promise.resolve();
    target.__ascendraBaseData = data;
    target.__ascendraBaseLayout = layout;
    target.__ascendraConfig = { responsive: true, displayModeBar: false, ...config };
    const themedData = window.ascendraCharts.dataForTheme(data, target);
    const themedLayout = window.ascendraCharts.layoutForTheme(layout, target);
    const detachClick = () => {
      if (target.__ascendraPlotlyClick && typeof target.removeListener === 'function') {
        target.removeListener('plotly_click', target.__ascendraPlotlyClick);
      }
      target.__ascendraPlotlyClick = null;
    };
    const attachClick = () => {
      detachClick();
      if (!dotNetReference || typeof target.on !== 'function') return;
      target.__ascendraPlotlyClick = event => {
        const point = event?.points?.[0];
        if (!point) return;
        // Un clic no debe dejar la capa de hover pegada sobre la barra:
        // Plotly puede conservarla hasta el siguiente movimiento del puntero.
        try { window.Plotly?.Fx?.unhover?.(target); }
        catch (_) { /* La gráfica pudo cambiar durante el clic. */ }
        const x = point.x == null ? '' : String(point.x);
        const traceName = point.data?.name ?? point.fullData?.name ?? '';
        dotNetReference.invokeMethodAsync('OnPlotlyClick', { x, traceName: String(traceName) })
          .catch(() => { /* La pantalla pudo cambiar antes de resolver el clic. */ });
      };
      target.on('plotly_click', target.__ascendraPlotlyClick);
    };
    const clearHover = () => {
      try { window.Plotly?.Fx?.unhover?.(target); }
      catch (_) { /* La gráfica pudo ser reemplazada durante el renderizado. */ }
    };
    const detachHover = () => {
      if (target.__ascendraMouseLeave) {
        target.removeEventListener('mouseleave', target.__ascendraMouseLeave);
      }
      target.__ascendraMouseLeave = null;
    };
    const attachHover = () => {
      detachHover();
      target.__ascendraMouseLeave = clearHover;
      target.addEventListener('mouseleave', target.__ascendraMouseLeave);
    };
    const attachInteractions = () => {
      attachClick();
      attachHover();
      if (target.closest('.personal-chart-card')) personalCharts.decorate(target);
    };
    target.__ascendraClearHover = clearHover;
    target.__ascendraRebindInteractions = attachInteractions;
    return window.ascendraCharts.ensurePlotly()
      .then(() => window.ascendraCharts.queueRender(target, () => {
        clearHover();
        return window.Plotly.react(target, themedData, themedLayout, target.__ascendraConfig)
          .then(attachInteractions);
      }))
      .catch(() => { /* La pantalla mantiene sus tablas aun si la CDN falla. */ });
  },
  // Mantiene ordenados los renders que puede disparar Blazor al mismo tiempo
  // que se cambia la apariencia. Plotly nunca pinta dos estados en paralelo.
  queueRender: (target, render) => {
    const prior = target.__ascendraRenderQueue || Promise.resolve();
    const next = prior.catch(() => undefined).then(render);
    target.__ascendraRenderQueue = next;
    return next;
  },
  layoutForTheme: (layout, target) => {
    const theme = window.ascendraCharts.themeFor(target);
    const themed = {
      ...(layout || {}),
      autosize: true,
      // Nunca dejamos que Plotly interpole un lienzo blanco entre cambios de tema:
      // las gráficas se dibujan sobre el vidrio de la tarjeta.
      paper_bgcolor: 'rgba(0,0,0,0)',
      plot_bgcolor: 'rgba(0,0,0,0)',
      font: { ...((layout || {}).font || {}), color: theme.ink || layout?.font?.color || '#111827' },
      title: { ...((layout || {}).title || {}), font: { ...((layout || {}).title?.font || {}), color: theme.axis } },
      xaxis: { ...((layout || {}).xaxis || {}), gridcolor: theme.grid, linecolor: theme.grid, tickfont: { ...((layout || {}).xaxis?.tickfont || {}), color: theme.axis } },
      yaxis: { ...((layout || {}).yaxis || {}), gridcolor: theme.grid, linecolor: theme.grid, tickfont: { ...((layout || {}).yaxis?.tickfont || {}), color: theme.muted } },
      legend: { ...((layout || {}).legend || {}), font: { ...((layout || {}).legend?.font || {}), color: theme.muted } },
      hoverlabel: {
        bgcolor: theme.hoverBackground,
        bordercolor: theme.hoverBorder,
        font: { color: theme.hoverInk, family: '-apple-system, BlinkMacSystemFont, Segoe UI, sans-serif' }
      }
    };
    return target.closest('.personal-chart-card') ? personalCharts.layout(themed, target) : themed;
  },
  themeFor: target => {
    const shell = target.closest('.app-shell');
    if (shell?.classList.contains('theme-dark')) {
      return { ink: '#edf4ff', axis: '#edf4ff', muted: '#a9bad0', grid: 'rgba(157,180,214,.16)', hoverBackground: 'rgba(14, 27, 45, .94)', hoverBorder: 'rgba(210, 228, 250, .38)', hoverInk: '#f7fbff' };
    }
    if (shell?.classList.contains('theme-pink')) {
      const styles = getComputedStyle(shell);
      const ink = styles.getPropertyValue('--ink').trim();
      return {
        ink, axis: ink, muted: styles.getPropertyValue('--ink-muted').trim(),
        grid: styles.getPropertyValue('--line').trim(),
        hoverBackground: 'rgba(48, 41, 56, .95)', hoverBorder: 'rgba(249, 220, 225, .56)', hoverInk: '#fffbfc'
      };
    }
    if (shell?.classList.contains('theme-sierra')) {
      return { ink: '#20362f', axis: '#20362f', muted: '#5b7168', grid: 'rgba(47, 78, 67, .18)', hoverBackground: 'rgba(26, 53, 47, .95)', hoverBorder: 'rgba(233, 211, 157, .56)', hoverInk: '#fffdf7' };
    }
    if (shell?.classList.contains('theme-aurora')) {
      return { ink: '#eefbff', axis: '#effdff', muted: '#c4ddea', grid: 'rgba(158, 218, 238, .19)', hoverBackground: 'rgba(6, 22, 43, .96)', hoverBorder: 'rgba(153, 238, 222, .45)', hoverInk: '#f6ffff' };
    }
    if (shell?.classList.contains('theme-oceano')) {
      return { ink: '#effbff', axis: '#f0fdff', muted: '#c1dde8', grid: 'rgba(151, 219, 230, .19)', hoverBackground: 'rgba(4, 30, 52, .96)', hoverBorder: 'rgba(129, 230, 233, .42)', hoverInk: '#f5ffff' };
    }
    if (shell?.classList.contains('theme-ambar')) {
      return { ink: '#fff4e5', axis: '#fff4e5', muted: '#e3c7a6', grid: 'rgba(234, 189, 132, .18)', hoverBackground: 'rgba(38, 28, 23, .96)', hoverBorder: 'rgba(255, 206, 144, .45)', hoverInk: '#fff9f0' };
    }
    if (shell?.classList.contains('theme-kintsugi')) {
      return { ink: '#f1ede5', axis: '#f1ede5', muted: '#c5c4bd', grid: 'rgba(221, 218, 205, .16)', hoverBackground: 'rgba(25, 27, 28, .97)', hoverBorder: 'rgba(210, 166, 80, .56)', hoverInk: '#fbf5e9' };
    }
    return { ink: '#111827', axis: '#111827', muted: '#172235', grid: 'rgba(47,68,94,.16)', hoverBackground: 'rgba(14, 27, 45, .94)', hoverBorder: 'rgba(210, 228, 250, .38)', hoverInk: '#f7fbff' };
  },
  dataForTheme: (data, target) => {
    const isDark = Boolean(target.closest('.theme-dark'));
    const isPink = Boolean(target.closest('.theme-pink'));
    const isSierra = Boolean(target.closest('.theme-sierra'));
    const isAurora = Boolean(target.closest('.theme-aurora'));
    const isOceano = Boolean(target.closest('.theme-oceano'));
    const isAmbar = Boolean(target.closest('.theme-ambar'));
    const isKintsugi = Boolean(target.closest('.theme-kintsugi'));
    const personal = target.closest('.personal-chart-card');
    const styles = getComputedStyle(target);
    const status = {
      'Esperando pago': styles.getPropertyValue('--promise-open').trim(),
      Pagada: styles.getPropertyValue('--promise-paid').trim(),
      'No pagó': styles.getPropertyValue('--promise-failed').trim(),
      Robada: styles.getPropertyValue('--promise-stolen').trim(),
      Duplicada: styles.getPropertyValue('--promise-duplicate').trim()
    };
    const palette = isKintsugi ? {
      recovery: { '#1f9b72': '#6c96c3', '#c38d25': '#d2a650', '#c74857': '#c77a69', 'rgba(124,145,169,.48)': 'rgba(166, 167, 161, .42)' },
      recoveryFallback: ['#6c96c3', '#d2a650', '#b5b4ad', '#bea16a'],
      line: 'rgba(242, 232, 209, .62)',
      externalText: '#f1ede5',
      heatmap: [[0, '#202221'], [.26, '#4d4f4d'], [.55, '#668eb8'], [.77, '#c6a158'], [1, '#ecd187']]
    } : isAmbar ? {
      recovery: { '#1f9b72': '#d1a264', '#c38d25': '#e1b360', '#c74857': '#c8776b', 'rgba(124,145,169,.48)': 'rgba(185, 139, 105, .43)' },
      line: 'rgba(255, 239, 214, .68)',
      externalText: '#fff3e2'
    } : isSierra ? {
      recovery: { '#1f9b72': '#67ad8d', '#c38d25': '#d2a449', '#c74857': '#b97878', 'rgba(124,145,169,.48)': 'rgba(119, 143, 132, .46)' },
      line: 'rgba(255,250,239,.70)',
      externalText: '#20362f'
    } : isPink ? {
      recovery: { '#1f9b72': '#8ecba7', '#c38d25': '#e2bd47', '#c74857': '#ae90dc', 'rgba(124,145,169,.48)': 'rgba(161, 151, 180, .45)' },
      line: 'rgba(255,255,255,.72)',
      externalText: styles.getPropertyValue('--ink').trim()
    } : isAurora ? {
      recovery: { '#1f9b72': '#65d9c1', '#c38d25': '#8da8f5', '#c74857': '#bf8bd7', 'rgba(124,145,169,.48)': 'rgba(130, 160, 198, .42)' },
      line: 'rgba(218,253,252,.64)',
      externalText: '#effdff'
    } : isOceano ? {
      recovery: { '#1f9b72': '#55c9b7', '#c38d25': '#4fa6cf', '#c74857': '#678bc3', 'rgba(124,145,169,.48)': 'rgba(120, 176, 195, .38)' },
      line: 'rgba(220,253,255,.62)',
      externalText: '#f0fdff'
    } : personal ? {
      recovery: { '#1f9b72': status.Pagada, '#c38d25': status.Robada, '#c74857': status['No pagó'] },
      line: 'rgba(255,255,255,.62)',
      externalText: isDark ? '#ffffff' : '#122138'
    } : null;
    if (!palette) return data;
    const normalizeColorKey = value => String(value ?? '').replace(/\s+/g, '').toLowerCase();
    const metallicRecoveryColor = (value, largest) => {
      const amount = Math.max(0, Number(value) || 0);
      const ratio = largest > 0 ? amount / largest : 0;
      if (ratio >= .8) return '#6c96c3';
      if (ratio >= .55) return '#d2a650';
      if (ratio > .2) return '#b5b4ad';
      return amount > 0 ? '#bea16a' : 'rgba(166, 167, 161, .42)';
    };
    return data.map((trace, index) => {
      if (trace?.type === 'heatmap' && palette.heatmap) {
        return {
          ...trace,
          colorscale: palette.heatmap,
          colorbar: { ...(trace.colorbar || {}), tickfont: { ...((trace.colorbar || {}).tickfont || {}), color: palette.externalText } }
        };
      }
      if (trace?.type !== 'bar' || !trace.marker) return trace;
      const statusColor = status[trace.name];
      const recoveryValues = Array.isArray(trace.y) ? trace.y.map(value => Number(value) || 0) : [];
      const recoveryMaximum = Math.max(0, ...recoveryValues);
      const color = statusColor
        ? statusColor
        : isKintsugi && Array.isArray(trace.marker.color) && recoveryValues.length === trace.marker.color.length
          ? recoveryValues.map(value => metallicRecoveryColor(value, recoveryMaximum))
          : Array.isArray(trace.marker.color)
            ? trace.marker.color.map((value, index) => palette.recovery[normalizeColorKey(value)] ?? palette.recoveryFallback?.[index % palette.recoveryFallback.length] ?? value)
            : trace.marker.color;
      return {
        ...trace,
        ...(personal ? { constraintext: 'none' } : {}),
        // Un grupo por estado deja que Plotly distribuya las cápsulas en
        // varias filas sin alterar el orden de lectura de la barra apilada.
        ...(personal && statusColor ? { legendgroup: trace.name, legendrank: -index } : {}),
        ...(trace.textposition === 'outside' ? { textfont: { ...(trace.textfont || {}), color: palette.externalText } } : {}),
        marker: { ...trace.marker, color, line: { ...(trace.marker.line || {}), color: palette.line } }
      };
    });
  },
  refreshTheme: () => {
    if (!window.Plotly) return Promise.resolve();
    // Un único react evita que restyle y relayout compitan por las capas SVG.
    // También devolvemos la promesa para que Blazor no continúe hasta terminar.
    return Promise.all([...document.querySelectorAll('.plotly-chart')]
      .filter(target => target.__ascendraBaseData && target.__ascendraBaseLayout)
      .map(target => {
        const themedData = window.ascendraCharts.dataForTheme(target.__ascendraBaseData, target);
        const themedLayout = window.ascendraCharts.layoutForTheme(target.__ascendraBaseLayout, target);
        return window.ascendraCharts.queueRender(target, () => {
          target.__ascendraClearHover?.();
          return window.Plotly.react(
            target,
            themedData,
            themedLayout,
            target.__ascendraConfig || { responsive: true, displayModeBar: false }
          ).then(() => target.__ascendraRebindInteractions?.());
        });
      }));
  },
  dispose: id => {
    const target = document.getElementById(id);
    if (target?.__personalRedraw) {
      target.removeListener('plotly_afterplot', target.__personalRedraw);
      target.__personalRedraw = null;
    }
    target?.__ascendraClearHover?.();
    if (target?.__ascendraPlotlyClick && typeof target.removeListener === 'function') {
      target.removeListener('plotly_click', target.__ascendraPlotlyClick);
    }
    if (target?.__ascendraMouseLeave) {
      target.removeEventListener('mouseleave', target.__ascendraMouseLeave);
    }
    if (target) {
      target.__ascendraPlotlyClick = null;
      target.__ascendraMouseLeave = null;
      target.__ascendraClearHover = null;
      target.__ascendraRebindInteractions = null;
      target.__ascendraBaseData = null;
      target.__ascendraBaseLayout = null;
      target.__ascendraConfig = null;
      target.__ascendraRenderQueue = null;
    }
    if (target && window.Plotly) window.Plotly.purge(target);
  }
};

// Conserva el SVG y los eventos de Plotly. Los adornos se reconstruyen al
// redimensionar el gráfico, cambiar de tema o alternar series en la leyenda.
const personalCharts = {
  layout(layout, target) {
    const stacked = layout.barmode === 'stack';
    const { xaxis, yaxis, legend, hoverlabel } = layout;
    // Tras redimensionar, Plotly usa altura porcentual en sus contenedores.
    target.style.height = layout.height + 'px';
    return {
      ...layout,
      title: { text: '' },
      font: { ...layout.font, family: getComputedStyle(target).fontFamily },
      margin: { l: 30, r: 16, t: stacked ? 12 : 30, b: 38 },
      bargap: .29,
      barcornerradius: 10,
      xaxis: { ...xaxis, showgrid: false, automargin: true, ticklen: 7, ticks: 'outside', tickcolor: 'transparent' },
      yaxis: {
        ...yaxis, automargin: true, title: { text: '' }, zerolinecolor: yaxis.gridcolor,
        nticks: 6
      },
      legend: {
        ...legend, y: 1.05, x: .5, xanchor: 'center', bgcolor: 'rgba(0,0,0,0)',
        traceorder: 'grouped', tracegroupgap: 12,
        font: { ...legend.font, size: 12 }
      },
      hoverlabel: { ...hoverlabel, align: 'left', font: { ...hoverlabel.font, size: 13 } }
    };
  },

  decorate(target) {
    if (!target.__personalRedraw) {
      target.__personalRedraw = () => personalCharts.paint(target);
      target.on('plotly_afterplot', target.__personalRedraw);
    }
    personalCharts.paint(target);

    const week = target.__ascendraBaseLayout.title.text;
    if (week !== target.__personalWeek && !matchMedia('(prefers-reduced-motion: reduce)').matches) {
      target.querySelector('.barlayer')?.animate(
        [{ transform: 'scaleY(0)', opacity: .3 }, { transform: 'scaleY(1)', opacity: 1 }],
        { duration: 420, easing: 'cubic-bezier(.22,.72,.3,1)' }
      );
    }
    target.__personalWeek = week;
  },

  paint(target) {
    const svg = target.querySelector('svg.main-svg');
    if (!svg) return;
    const create = name => document.createElementNS('http://www.w3.org/2000/svg', name);
    const defs = create('defs');
    defs.classList.add('personal-gradients');
    const gradients = new Map();
    const bars = Array.from(svg.querySelectorAll('.barlayer .point > path'), path => ({
      path, box: path.getBBox(), label: path.parentNode.querySelector('.bartext')
    }));
    for (const { path, box, label } of bars) {
      // Los segmentos vacíos no deben dejar rayas en el eje ni sobre otras barras.
      const empty = box.height === 0;
      path.style.visibility = empty ? 'hidden' : '';
      if (empty) continue;
      // Aprovecha el espacio entre columnas para los importes. Dentro de la
      // barra, reserva sólo un píxel por lado para cifras de una sola promesa.
      if (label?.textContent) {
        const inside = label.classList.contains('bartext-inside');
        const available = inside ? box.height - 2 : box.width * 1.32 / (label.textContent.length * .55);
        label.style.fontSize = Math.min(12, Math.max(7, available)) + 'px';
      }
      const color = path.style.fill;
      if (!color || color === 'none') continue;
      let id = gradients.get(color);
      if (!id) {
        id = target.id + '-glass-' + gradients.size;
        gradients.set(color, id);
        const gradient = create('linearGradient');
        gradient.id = id;
        gradient.setAttribute('x2', '0');
        gradient.setAttribute('y2', '1');
        gradient.style.color = color;
        for (const [offset, tint, amount] of [[0, 'white', 40], [.035, 'white', 14], [.38, '#0c2342', 8], [1, '#081a35', 28]]) {
          const stop = create('stop');
          stop.setAttribute('offset', offset);
          stop.style.stopColor = `color-mix(in srgb, currentColor, ${tint} ${amount}%)`;
          stop.setAttribute('stop-opacity', '.91');
          gradient.append(stop);
        }
        defs.append(gradient);
      }
      path.classList.add('glass-bar');
      path.style.setProperty('--bar-color', color);
      path.style.setProperty('--bar-fill', `url("#${id}") ${color}`);
    }
    svg.querySelector('.personal-gradients')?.remove();
    svg.append(defs);
  }
};

// El importe definitivo permanece en el DOM para Blazor y para copiarlo.
customElements.define('ascendra-counter', class extends HTMLElement {
  connectedCallback() {
    if (matchMedia('(prefers-reduced-motion: reduce)').matches) return;
    this.frame = requestAnimationFrame(start => {
      const label = this.textContent.trim();
      const currency = label.startsWith('$');
      const value = Number(label.replace(/[$,]/g, ''));
      if (!Number.isFinite(value) || value <= 0) return;
      const format = new Intl.NumberFormat('es-MX', currency ? { style: 'currency', currency: 'MXN' } : {});
      const update = now => {
        const t = (now - start) / 380;
        if (t >= 1 || label !== this.textContent.trim()) {
          delete this.dataset.frame;
          return;
        }
        const amount = value * (1 - (1 - t) ** 3);
        this.dataset.frame = format.format(currency ? amount : Math.floor(amount));
        this.frame = requestAnimationFrame(update);
      };
      update(start);
    });
  }
  disconnectedCallback() {
    cancelAnimationFrame(this.frame);
    delete this.dataset.frame;
  }
});

window.ascendraClipboard = {
  copy: async text => {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(text);
      return;
    }
    const area = document.createElement('textarea');
    area.value = text;
    area.style.position = 'fixed';
    area.style.opacity = '0';
    document.body.appendChild(area);
    area.select();
    document.execCommand('copy');
    area.remove();
  }
};

window.ascendraTeamConsole = {
  registerAgentSuggestionDismissal: (element, dotNetReference) => {
    if (!element) return;
    const priorHandler = element.__ascendraAgentSuggestionDismissal;
    if (priorHandler) document.removeEventListener('pointerdown', priorHandler, true);

    const closeOutside = event => {
      if (!element.isConnected) return;
      if (!element.contains(event.target)) {
        dotNetReference.invokeMethodAsync('CloseAgentSuggestionsFromOutside').catch(() => { });
      }
    };
    element.__ascendraAgentSuggestionDismissal = closeOutside;
    document.addEventListener('pointerdown', closeOutside, true);
  },
  unregisterAgentSuggestionDismissal: element => {
    const handler = element?.__ascendraAgentSuggestionDismissal;
    if (!handler) return;
    document.removeEventListener('pointerdown', handler, true);
    element.__ascendraAgentSuggestionDismissal = null;
  }
};

window.ascendraAnalysis = {
  registerDismissal: (element, dotNetReference) => {
    if (!element) return;
    const priorHandler = element.__ascendraAnalysisDismissal;
    if (priorHandler) document.removeEventListener('pointerdown', priorHandler, true);

    const closeOutside = event => {
      if (!element.isConnected) return;
      if (!element.contains(event.target)) {
        dotNetReference.invokeMethodAsync('CloseFilterMenuFromOutside').catch(() => { });
      }
    };
    element.__ascendraAnalysisDismissal = closeOutside;
    document.addEventListener('pointerdown', closeOutside, true);
  },
  unregisterDismissal: element => {
    const handler = element?.__ascendraAnalysisDismissal;
    if (!handler) return;
    document.removeEventListener('pointerdown', handler, true);
    element.__ascendraAnalysisDismissal = null;
  }
};
