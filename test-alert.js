const fs = require('fs');
const control = require('./control');
const mode = process.argv[2];
const keepAlive = setInterval(() => {}, 1000);
control.on('exitRequested', () => process.exit(17));
(async () => {
    let message = 'Zażółć gęślą jaźń\nThis message does not stop the application.';
    if (mode === 'startup-error') message = 'The application could not start.';
    fs.writeFileSync('message', message);
    if (!await control.alert(message)) throw new Error('Alert was not acknowledged.');
    fs.writeFileSync('ack', String(process.pid));
    if (mode === 'startup-error') process.exit(1);
})().catch(error => { console.error(error); clearInterval(keepAlive); process.exit(2); });
