// Saves text made on the server as a file, without a round trip through another URL.
// Used for report exports (TEAM-24); the export itself is authorized and logged on the server.
export function saveText(fileName, mimeType, text) {
    const blob = new Blob([text], { type: mimeType });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = fileName;
    document.body.appendChild(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
}
