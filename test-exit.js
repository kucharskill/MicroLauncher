const fs = require('fs');
const net = require('net');
const { spawn } = require('child_process');
const mode = process.argv[2];
const child = spawn(process.execPath, ['-e', 'setInterval(() => {}, 1000)'], { stdio: 'ignore', windowsHide: true });
const keepAlive = setInterval(() => {}, 1000);
if (mode === 'helper') {
    const control = require('./control');
    control.on('exitRequested', () => {
        fs.writeFileSync('requests', '1');
        control.extendExitTimeout();
        setTimeout(() => process.exit(17), 200);
    });
    fs.writeFileSync('ready', String(child.pid));
} else if (mode === 'no-client' || mode === 'natural') {
    fs.writeFileSync('ready', String(child.pid));
    if (mode === 'natural') setTimeout(() => process.exit(17), 300);
} else {
    function connect() {
        const socket = net.createConnection(process.env.NODE_LAUNCHER_PIPE);
        let buffer = '';
        let requests = 0;
        socket.on('connect', () => {
            // An unsolicited extension must not start an exit sequence.
            socket.write('{"type":"extendExitTimeout"}\n');
            if (mode !== 'late-client') fs.writeFileSync('ready', String(child.pid));
        });
        socket.on('error', () => {});
        socket.on('data', chunk => {
            buffer += chunk;
            let end;
            while ((end = buffer.indexOf('\n')) >= 0) {
                const message = JSON.parse(buffer.slice(0, end));
                buffer = buffer.slice(end + 1);
                if (message.type !== 'exitRequested') continue;
                fs.writeFileSync('requests', String(++requests));
                const extend = () => socket.write('{"type":"extendExitTimeout"}\n');
                if (mode === 'session-timeout') {
                    setInterval(extend, 100);
                    setTimeout(() => process.exit(17), 4500);
                } else if (mode === 'graceful' || mode === 'late-client' || mode === 'session') {
                    extend();
                    setTimeout(() => process.exit(17), 200);
                } else if (mode === 'extend') {
                    // Fragmented and multiple messages must be supported.
                    socket.write('{"type":"extend');
                    socket.write('ExitTimeout"}\n{"type":"unknown"}\n');
                    const interval = setInterval(extend, 200);
                    setTimeout(() => { clearInterval(interval); process.exit(17); }, 1100);
                } else if (mode === 'stop-extending') {
                    setTimeout(extend, 200);
                    setTimeout(extend, 400);
                } else if (mode === 'noise') {
                    setInterval(() => {
                        process.stdout.write('still working\n');
                        process.stderr.write('still working\n');
                        socket.write('not json\n{"type":"log"}\n');
                    }, 50);
                }
            }
        });
    }
    if (mode === 'late-client') {
        fs.writeFileSync('ready', String(child.pid));
        setTimeout(connect, 150);
    } else connect();
}
