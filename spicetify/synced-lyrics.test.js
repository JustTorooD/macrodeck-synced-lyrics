// Runs synced-lyrics.js against a stand-in for Spotify: node --test spicetify/synced-lyrics.test.js
const { test, beforeEach } = require("node:test");
const assert = require("node:assert");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const code = fs.readFileSync(path.join(__dirname, "synced-lyrics.js"), "utf8");
const song = (id, kind = "track") => ({ item: { uri: `spotify:${kind}:${id}`, metadata: { title: id, artist_name: "Artist", album_title: "Album", duration: "100000" } } });
let sent, sockets, timers, listeners, player, now;

beforeEach(() => {
    sent = [];
    sockets = [];
    timers = [];
    listeners = {};
    now = 0;
    player = {
        data: song("one"), position: 0, playing: true,
        addEventListener: (name, listener) => { listeners[name] = listener; },
        getProgress: () => player.position,
        isPlaying: () => player.playing,
    };
    class FakeSocket {
        static OPEN = 1;
        readyState = 1;
        constructor(address) { this.address = address; sockets.push(this); }
        send(text) { sent.push(JSON.parse(text)); }
    }
    vm.runInNewContext(code, {
        Spicetify: { Player: player, Queue: { nextTracks: [{ contextTrack: { uri: "spotify:track:two", metadata: song("two").item.metadata } }] } },
        WebSocket: FakeSocket,
        Date: { now: () => now },
        setTimeout: (run, ms) => timers.push({ run, ms }),
        setInterval: () => {},
    });
    sockets[0].onopen();
});

test("sends the song, its place and the next song to this PC only", () => {
    assert.equal(sockets[0].address, "ws://127.0.0.1:43220");
    assert.deepEqual(sent, [{ title: "one", artist: "Artist", album: "Album", duration: 100000, position: 0, playing: true,
        next: { title: "two", artist: "Artist", album: "Album", duration: 100000 } }]);
});

test("a song change sends the new song while Spotify still names the old one", () => {
    listeners.songchange({ data: song("two") });
    assert.equal(sent.at(-1).title, "two");
    player.data = song("two");
    timers.find(t => t.ms === 1000).run();
    assert.equal(sent.length, 3);
    assert.equal(sent.at(-1).title, "two");
});

test("a song change Spotify never announced is sent on the next progress tick, once", () => {
    player.data = song("two");
    listeners.onprogress();
    listeners.onprogress();
    assert.deepEqual(sent.map(s => s.title), ["one", "two"]);
});

test("a seek is sent, plain playing is not", () => {
    now = 1000;
    player.position = 1000;
    listeners.onprogress();
    assert.equal(sent.length, 1);
    player.position = 60000;
    listeners.onprogress();
    assert.equal(sent.at(-1).position, 60000);
});

test("an ad or a podcast is sent as nothing playing", () => {
    for (const kind of ["ad", "episode"]) {
        listeners.songchange({ data: song("other", kind) });
        assert.deepEqual(sent.at(-1), {});
    }
});

test("connects again after the plugin closes, at most 5 s apart", () => {
    for (let i = 0; i < 5; i++) {
        sockets.at(-1).onclose();
        timers.at(-1).run();
    }
    assert.equal(sockets.length, 6);
    assert.deepEqual(timers.map(t => t.ms), [1000, 2000, 4000, 5000, 5000]);
});
