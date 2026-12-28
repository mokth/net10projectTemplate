export function createPreview(bytes) {
    return URL.createObjectURL(new Blob([bytes], { type: "application/pdf" }));
}

export function revokePreview(url) {
    URL.revokeObjectURL(url);
}

