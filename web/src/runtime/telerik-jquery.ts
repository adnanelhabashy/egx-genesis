import jQuery from 'jquery'

// Telerik's UMD bundles reference the global `$` at evaluation time; set it before they load.
const globals = window as unknown as { $?: typeof jQuery; jQuery?: typeof jQuery }
globals.$ ??= jQuery
globals.jQuery ??= jQuery
