export function resetMouseTracking(term) {
  // xterm 6 exposes the current mode publicly, but only its mouse service can
  // reset it synchronously, before the parser handles the next application's output.
  term._core.coreMouseService.reset();
}

export function recoverMouseAtShell(term) {
  term.buffer.onBufferChange(buffer => {
    if (buffer.type === 'normal' && term.modes.mouseTrackingMode !== 'none') resetMouseTracking(term);
  });
  // A prompt inside a full-screen multiplexer still belongs to its mouse UI.
  for (const code of [133, 633]) {
    term.parser.registerOscHandler(code, data => {
      if (data.split(';', 1)[0] === 'A' && term.buffer.active.type === 'normal'
          && term.modes.mouseTrackingMode !== 'none') resetMouseTracking(term);
      return false;
    });
  }
}
