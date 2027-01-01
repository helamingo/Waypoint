window.waypointPlaySound = async function (url, volume) {
    try {
        const audio = new Audio(url);
        audio.volume = Math.max(0, Math.min(1, (volume || 0) / 300));
        await audio.play();
        return '';
    } catch (e) {
        return e && e.message ? e.message : 'playback failed';
    }
};
