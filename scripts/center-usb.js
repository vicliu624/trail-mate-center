// Runs only in Center's three packaged pages. A normal visit uses Web Serial.
(() => {
    const ticket = /^#center=([A-F0-9]{64})$/.exec(location.hash);
    if (!ticket) return;
    history.replaceState(history.state, '', location.pathname + location.search);
    const zh = new URLSearchParams(location.search).get('lang') === 'zh-Hans';
    const message = zh ? '与 Center 的连接已结束，请从 Center 重新打开工具。'
        : 'Center connection ended. Reopen the tool from Center.';
    const socket = new WebSocket('ws://' + location.host + '/center-usb', 'center.' + ticket[1]);
    socket.binaryType = 'arraybuffer';
    let stream = null;
    const ready = new Promise(resolve => {
        socket.onopen = () => resolve(true);
        socket.onclose = () => {
            resolve(false);
            stream?.error(new Error(message));
            stream = null;
        };
    });
    socket.onmessage = event => stream?.enqueue(new Uint8Array(event.data));
    addEventListener('pagehide', () => socket.close(), {once: true});
    const port = {
        async open() {
            if (!await ready || socket.readyState !== WebSocket.OPEN) throw new Error(message);
            if (stream) throw new Error('Busy');
            this.readable = new ReadableStream({
                start(controller) { stream = controller; },
                cancel() { stream = null; }
            });
            this.writable = new WritableStream({
                write(bytes) {
                    if (socket.readyState !== WebSocket.OPEN) throw new Error(message);
                    socket.send(bytes);
                }
            });
        },
        async setSignals() {},
        async close() {
            stream = null;
            this.readable = this.writable = null;
        }
    };
    // Do not silently fall back to another physical device if sharing ends.
    Object.defineProperty(navigator, 'serial', { value: Object.freeze({
        async requestPort() {
            if (!await ready || socket.readyState !== WebSocket.OPEN) throw new Error(message);
            return port;
        }
    }) });
})();
