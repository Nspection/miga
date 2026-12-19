/*
 * Vector paths below are transcribed from the reference resources:
 * miga_android/app/src/main/res/drawable/ic_*.xml (24 × 24 viewport)
 * MIGA Agent/MainWindow.xaml (Power / Add button Path Data).
 */
(function (root) {
  'use strict';
  const MigaDesign = root.MigaDesign = root.MigaDesign || {};

  const androidStrokes = {
    tunnel: [
      ['M17.3,5.8 A8,8 0,1 1,6.7 5.8', 1.5, 'round', 'round'],
      ['M12,2 L12,11', 1.5, 'round', 'round']
    ],
    servers: [
      ['M4,3.5 L20,3.5 Q21,3.5 21,4.5 L21,9 Q21,10 20,10 L4,10 Q3,10 3,9 L3,4.5 Q3,3.5 4,3.5 Z M4,14 L20,14 Q21,14 21,15 L21,19.5 Q21,20.5 20,20.5 L4,20.5 Q3,20.5 3,19.5 L3,15 Q3,14 4,14 Z', 1.5, 'round', 'round'],
      ['M6,6.75 L8,6.75 M6,17.25 L8,17.25', 1.5, 'round', 'round']
    ],
    routes: [
      ['M8,12 L13,12 Q16,12 16,9 L16,8 M8,12 L13,12 Q16,12 16,15 L16,16', 1.5, 'round', 'round'],
      ['M4,10 L7,10 Q8,10 8,11 L8,13 Q8,14 7,14 L4,14 Q3,14 3,13 L3,11 Q3,10 4,10 Z M16,3 L19,3 Q20,3 20,4 L20,6 Q20,7 19,7 L16,7 Q15,7 15,6 L15,4 Q15,3 16,3 Z M16,17 L19,17 Q20,17 20,18 L20,20 Q20,21 19,21 L16,21 Q15,21 15,20 L15,18 Q15,17 16,17 Z', 1.5, 'round', 'round']
    ],
    arrowBack: [
      ['M20,12 L4,12 M11,5 L4,12 L11,19', 2, 'round', 'round']
    ]
  };
  const androidFills = {
    share: 'M18,16a3,3 0,0 0,-2.5 1.3L8.9,13.5a3,3 0,0 0,0 -3L15.5,6.7a3,3 0,1 0,-1 -1.7L8,8.8a3.5,3.5 0,1 0,0 6.4l6.6,3.8a3.4,3.4 0,1 0,3.4 -3z',
    settings: 'M19.4,13a7.1,7.1 0,0 0,0 -2l2,-1.6 -2,-3.5 -2.4,1a7.6,7.6 0,0 0,-1.8 -1L15,3h-5l-0.4,2.9a7.6,7.6 0,0 0,-1.8 1l-2.4,-1 -2,3.5 2,1.6a7.1,7.1 0,0 0,0 2l-2,1.6 2,3.5 2.4,-1a7.6,7.6 0,0 0,1.8 1L10,21h5l0.3,-2.9a7.6,7.6 0,0 0,1.8 -1l2.4,1 2,-3.5zM12.5,15.5a3.5,3.5 0,1 1,0 -7,3.5 3.5 0,0 1,0,7z',
    edit: 'M3,17.25V21h3.75L17.81,9.94l-3.75,-3.75L3,17.25z M20.71,7.04a1,1 0,0 0,0 -1.41l-2.34,-2.34a1,1 0,0 0,-1.41 0l-1.83,1.83 3.75,3.75 1.83,-1.83z',
    more: 'M12,3 A2,2 0,1 1,12,7 A2,2 0,1 1,12,3 Z M12,10 A2,2 0,1 1,12,14 A2,2 0,1 1,12,10 Z M12,17 A2,2 0,1 1,12,21 A2,2 0,1 1,12,17 Z'
  };
  const names = {
    TUNNEL: 'tunnel', SERVERS: 'servers', SHARE: 'share', ROUTES: 'routes',
    SETTINGS: 'settings', ARROW_BACK: 'arrowBack', EDIT: 'edit', MORE: 'more'
  };

  function androidIcon(name, cls) {
    const key = names[String(name || '').toUpperCase()] || name;
    const className = cls ? ` class="${cls}"` : '';
    if (androidFills[key]) {
      const rule = key === 'settings' || key === 'share' ? ' fill-rule="evenodd"' : '';
      return `<svg${className} viewBox="0 0 24 24" width="24" height="24" aria-hidden="true" focusable="false"><path fill="currentColor"${rule} d="${androidFills[key]}"/></svg>`;
    }
    const paths = androidStrokes[key] || androidStrokes.tunnel;
    return `<svg${className} viewBox="0 0 24 24" width="24" height="24" aria-hidden="true" focusable="false">` +
      paths.map(([d, width, cap, join]) => `<path fill="none" stroke="currentColor" stroke-width="${width}" stroke-linecap="${cap}" stroke-linejoin="${join}" d="${d}"/>`).join('') +
      '</svg>';
  }

  // Exact Path.Data values from HomeActionStyle in MainWindow.xaml.
  function windowsActionIcon(kind) {
    const d = kind === 'add'
      ? 'M 12,0 V 24 M 0,12 H 24'
      : 'M 12,0 V 12 M 5,4 A 10,10 0 1 0 19,4';
    return `<svg viewBox="0 0 24 24" width="30" height="30" aria-hidden="true" focusable="false"><path fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round" d="${d}"/></svg>`;
  }
  function windowsChevron() {
    return '<svg viewBox="0 0 9 6" width="9" height="6" aria-hidden="true" focusable="false"><path d="M 1,1 L 4,4 L 7,1" fill="none" stroke="currentColor" stroke-width="1.8"/></svg>';
  }

  MigaDesign.icons = { android: androidIcon, windowsAction: windowsActionIcon, windowsChevron };
})(typeof globalThis !== 'undefined' ? globalThis : this);
