// Serialise first sends across tabs so two new cookies cannot overwrite one another.
export function checkGuestCookie(checkId) {
    const check = async () => {
        const post = () => fetch("/chat/guest-cookie", {
            method: "POST",
            mode: "same-origin",
            credentials: "same-origin",
            redirect: "error",
            headers: { "X-Chat-Check": checkId }
        });
        // A newly issued HttpOnly cookie has to come back on a second request.
        if ((await post()).status === 202) await post();
    };
    return navigator.locks ? navigator.locks.request("sw-chat-cookie", check) : check();
}

export function download(bytes, filename = "swdata-submissions.json") {
    const link = document.createElement("a");
    link.href = URL.createObjectURL(new Blob([bytes], { type: "application/json" }));
    link.download = filename;
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 1000);
}
