// Run with Node and sharp. The ICO stores lossless PNG frames at each Windows scale.
const fs = require('node:fs');
const path = require('node:path');
const sharp = require('sharp');
const root = path.resolve(__dirname, '../..');
const svg = fs.readFileSync(path.join(__dirname, 'icon-f.svg'), 'utf8');
const render = (source, size) => sharp(Buffer.from(source)).resize(size, size).png().toBuffer();
const write = (file, bytes) => fs.writeFileSync(path.join(root, file), bytes);

async function exportIcons() {
    const sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
    const header = Buffer.alloc(6 + 16 * sizes.length);
    header.writeUInt16LE(1, 2);
    header.writeUInt16LE(sizes.length, 4);
    let offset = header.length;
    const frames = [];
    for (const [index, size] of sizes.entries()) {
        const frame = await render(svg, size);
        const pos = 6 + 16 * index;
        header[pos] = header[pos + 1] = size % 256;
        header.writeUInt16LE(1, pos + 4);
        header.writeUInt16LE(32, pos + 6);
        header.writeUInt32LE(frame.length, pos + 8);
        header.writeUInt32LE(offset, pos + 12);
        offset += frame.length;
        frames.push(frame);
        if (size === 96) write('windows/src/Desktop/Assets/Brand.png', frame);
    }
    write('windows/src/Desktop/Assets/PhoneBridge.ico', Buffer.concat([header, ...frames]));
    for (const [name, size] of Object.entries({ StoreLogo: 50, Square44x44Logo: 44, Square150x150Logo: 150 })) {
        write('windows/packaging/Assets/' + name + '.png', await render(svg, size));
    }

    for (const [density, size] of Object.entries({mdpi: 48, hdpi: 72, xhdpi: 96, xxhdpi: 144, xxxhdpi: 192})) {
        const dir = 'android/app/src/main/res/mipmap-' + density;
        fs.mkdirSync(path.join(root, dir), {recursive: true});
        const rendered = await render(svg, size);
        write(dir + '/ic_launcher.png', rendered);
        write(dir + '/ic_launcher_pb2.png', rendered);
    }
    write('android/app/src/main/res/drawable-xxxhdpi/ic_notification_large.png', await render(svg, 256));

    const wave = svg.replace(/<rect[^>]*\/>/, '')
        .replace('id="wave"', 'id="wave" transform="translate(12.5 12.5) scale(.75)"');
    const foreground = await render(wave, 432);
    const pixels = await sharp(foreground).raw().toBuffer();
    for (let i = 0; i < pixels.length / 4; i++) {
        if (pixels[4 * i + 3] && Math.hypot(i % 432 - 215.5, Math.floor(i / 432) - 215.5) > 132)
            throw new Error('Foreground exceeds the 66 dp Android safe zone');
    }
    write('android/app/src/main/res/drawable-xxxhdpi/ic_launcher_foreground.png', foreground);
}
exportIcons().catch(error => { console.error(error); process.exitCode = 1; });
