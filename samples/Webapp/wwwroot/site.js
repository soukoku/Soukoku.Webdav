for (const link of document.querySelectorAll("a[data-office]")) {
    const documentUrl = new URL(link.getAttribute("href"), window.location.href);
    link.href = `${link.dataset.office}:ofe|u|${documentUrl.href}`;
}
