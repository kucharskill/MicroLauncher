// Optional control channel. Import this module from an application's entry point.
// Idle connections are unreferenced; an awaited alert stays alive until dismissed.
const net = require('net');
const { EventEmitter } = require('events');
const control = new EventEmitter();
let socket;
let buffer = '';
const alerts = new Map();
let sequence = 0;
let exiting = false;
function finishAlert(id, result) {
    const resolve = alerts.get(id);
    if (!resolve) return;
    alerts.delete(id);
    if (!alerts.size) socket.unref();
    resolve(result);
}
control.alert = message => {
    if (typeof message !== 'string' || !message.length || message.length > 3000) {
        return Promise.reject(new TypeError('Alert text must contain between 1 and 3000 characters.'));
    }
    return new Promise(resolve => {
        if (!socket || !socket.writable) return resolve(false);
        const id = String(++sequence);
        alerts.set(id, resolve);
        socket.ref();
        socket.write(JSON.stringify({ type: 'alert', id, message }) + '\n', error => {
            if (error) finishAlert(id, false);
        });
    });
};

// Keep the event loop alive until the launcher confirms shutdown or the pipe closes.
control.restart = () => new Promise(resolve => {
    if (exiting || !socket || !socket.writable) return resolve(false);
    const finish = result => {
        clearTimeout(timer);
        control.off('exitRequested', accepted);
        socket.off('close', failed);
        if (!alerts.size) socket.unref();
        resolve(result);
    };
    const accepted = () => finish(true);
    const failed = () => finish(false);
    const timer = setTimeout(failed, 5000);
    socket.ref();
    control.once('exitRequested', accepted);
    socket.once('close', failed);
    socket.write('{"type":"restart"}\n', error => { if (error) failed(); });
});

control.extendExitTimeout = () => {
    if (socket && socket.writable) socket.write('{"type":"extendExitTimeout"}\n');
};

if (process.env.NODE_LAUNCHER_PIPE) {
    socket = net.createConnection(process.env.NODE_LAUNCHER_PIPE);
    socket.unref();
    socket.on('error', error => control.emit('connectionError', error));
    socket.on('close', () => { for (const id of alerts.keys()) finishAlert(id, false); });
    socket.on('data', chunk => {
        buffer += chunk.toString('utf8');
        let end;
        while ((end = buffer.indexOf('\n')) >= 0) {
            const line = buffer.slice(0, end);
            buffer = buffer.slice(end + 1);
            let message;
            try { message = JSON.parse(line); } catch { continue; }
            if (message && message.type === 'exitRequested') {
                exiting = true;
                control.emit('exitRequested');
            }
            if (message && message.type === 'alertDismissed') finishAlert(message.id, true);
        }
    });
}

module.exports = control;
