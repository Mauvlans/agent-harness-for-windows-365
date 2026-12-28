// Closed diagnostic vocabulary. Never surface SDK exception messages or URLs.
const codes = new Set(['native_unavailable','native_module_failed','viewer_ticket_invalid','sdk_load_failed','sdk_load_timeout','csp_blocked','sdk_connect_timeout','sdk_error','sdk_disconnected','sdk_expired','sdk_iframe_load_failed','sdk_start_failed','sdk_join_failed','sdk_reconnect_failed','sdk_credentials_invalid','sdk_connect_failed','viewer_ticket_network','viewer_redeem_network']);
export function viewerReason(error, fallback='native_unavailable') {
  const code = typeof error === 'string' ? error : error?.code;
  return typeof code === 'string' && (codes.has(code) || /^viewer_(ticket|redeem)_[45][0-9]{2}$/.test(code)) ? code : codes.has(fallback) ? fallback : 'native_unavailable';
}
export function viewerError(code) { const e=new Error('Native video unavailable.');e.code=viewerReason(code);return e; }
