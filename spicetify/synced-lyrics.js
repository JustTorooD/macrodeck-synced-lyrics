// Synced Lyrics for Spotify: tells the Macro Deck plugin on this PC what Spotify plays, to the millisecond.
// Install: copy to Spicetify's Extensions folder, then run
//   spicetify config extensions synced-lyrics.js
//   spicetify apply
// It connects only to ws://127.0.0.1:43220 on this PC and sends the song's title, artist, album, length,
// position and whether it plays, plus the song queued next.
(function syncedLyrics() {
    if (!Spicetify?.Player?.addEventListener || !Spicetify.Queue) {
        setTimeout(syncedLyrics, 300);
        return;
    }

    const address = "ws://127.0.0.1:43220";
    // Resent now and then, so a plugin started after Spotify catches up and drift stays small.
    const resendMs = 5000;
    let socket = null;
    let retryMs = 1000;
    // The song last sent, so a change the songchange event missed is still sent on the next progress tick.
    let sentUri;

    function track(metadata) {
        if (!metadata?.title) {
            return null;
        }

        return {
            title: metadata.title,
            artist: metadata.artist_name ?? "",
            album: metadata.album_title ?? "",
            duration: Number(metadata.duration) || 0,
        };
    }

    function report(data) {
        const item = data?.item;
        // Ads and podcast episodes have no lyrics: sent as nothing playing.
        const song = item?.uri?.startsWith("spotify:track:") || item?.uri?.startsWith("spotify:local:")
            ? track(item.metadata)
            : null;
        const next = (Spicetify.Queue.nextTracks ?? [])
            .map(t => t?.contextTrack)
            .find(t => t?.uri?.startsWith("spotify:track:"));
        return JSON.stringify(song === null ? {} : {
            ...song,
            position: Spicetify.Player.getProgress(),
            playing: Spicetify.Player.isPlaying(),
            next: track(next?.metadata),
        });
    }

    // The event's own data when there is one: Spicetify.Player.data can still hold the old song as it fires.
    function send(data = Spicetify.Player.data) {
        if (socket?.readyState === WebSocket.OPEN) {
            sentUri = data?.item?.uri;
            socket.send(report(data));
        }
    }

    function connect() {
        socket = new WebSocket(address);
        socket.onopen = () => {
            retryMs = 1000;
            send();
        };
        // Macro Deck closed or the plugin not running: try again, a little slower each time. Capped low, since
        // a refused connection on this PC costs nothing and the lyrics should appear soon after Macro Deck starts.
        socket.onclose = () => {
            socket = null;
            setTimeout(connect, retryMs);
            retryMs = Math.min(retryMs * 2, 5000);
        };
    }

    // Again a second later, when the queue has moved on too and the song queued next is the new one.
    Spicetify.Player.addEventListener("songchange", event => {
        send(event?.data ?? Spicetify.Player.data);
        setTimeout(send, 1000);
    });
    Spicetify.Player.addEventListener("onplaypause", () => send());
    // A seek jumps the position; the progress event fires often, so only jumps are sent.
    let last = { at: Date.now(), position: 0 };
    Spicetify.Player.addEventListener("onprogress", () => {
        const now = Date.now();
        const position = Spicetify.Player.getProgress();
        const expected = last.position + (Spicetify.Player.isPlaying() ? now - last.at : 0);
        last = { at: now, position };
        if (Math.abs(position - expected) > 1500 || Spicetify.Player.data?.item?.uri !== sentUri) {
            send();
        }
    });
    setInterval(() => send(), resendMs);
    connect();
})();
