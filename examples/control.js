// Optional control channel. Import this module from an application's entry point.
// Idle connections are unreferenced; an awaited alert stays alive until dismissed.
const net = require('net');
const { EventEmitter } = require('events');
const control = new EventEmitter();
let socket;
let buffer = '';
const pending = new Map();
let sequence = 0;
let exiting = false;
function finish(id, result) {
    const request = pending.get(id);
    if (!request) return;
    clearTimeout(request.timer);
    pending.delete(id);
    if (!pending.size) socket.unref();
    request.resolve(result);
}
function send(fields, timeout) {
    return new Promise(resolve => {
        if (!socket || !socket.writable) return resolve(false);
        const id = String(++sequence);
        const timer = timeout ? setTimeout(() => finish(id, false), timeout) : undefined;
        pending.set(id, { resolve, timer });
        socket.ref();
        socket.write(JSON.stringify({ ...fields, id }) + '\n', error => {
            if (error) finish(id, false);
        });
    });
}
control.alert = message => {
    if (typeof message !== 'string' || !message.length || message.length > 3000) {
        return Promise.reject(new TypeError('Alert text must contain between 1 and 3000 characters.'));
    }
    return send({ type: 'alert', message });
};
control.notify = async (message, { title, type = 'info' } = {}) => {
    if (typeof message !== 'string' || !message.length || message.length > 255 || message.includes('\0'))
        throw new TypeError('Notification text must contain 1 to 255 characters without NUL.');
    if (title !== undefined && (typeof title !== 'string' || title.length > 63 || title.includes('\0')))
        throw new TypeError('Notification title must contain at most 63 characters without NUL.');
    if (!['info', 'warning', 'error'].includes(type))
        throw new TypeError('Notification type must be info, warning or error.');
    return send({ type: 'notify', message, title, level: type }, 5000);
};

// Keep the event loop alive until the launcher confirms shutdown or the pipe closes.
control.restart = () => new Promise(resolve => {
    if (exiting || !socket || !socket.writable) return resolve(false);
    const finish = result => {
        clearTimeout(timer);
        control.off('exitRequested', accepted);
        socket.off('close', failed);
        if (!pending.size) socket.unref();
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
    socket.on('close', () => { for (const id of pending.keys()) finish(id, false); });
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
            if (message && message.type === 'alertDismissed') finish(message.id, true);
            if (message && message.type === 'notifyResult') finish(message.id, message.accepted === true);
        }
    });
}

module.exports = control;
