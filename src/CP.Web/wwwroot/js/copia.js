// Pulsanti "Copia": <button data-copia="testo">. Conferma con un segno di spunta; se il browser non permette la copia, lo dice.
document.addEventListener('click', async e => {
    const b = e.target.closest('[data-copia]');
    if (!b) return;
    try {
        await navigator.clipboard.writeText(b.dataset.copia);
        b.classList.add('text-success');
        b.setAttribute('title', 'Copiato');
        setTimeout(() => b.classList.remove('text-success'), 1500);
    } catch {
        alert('Copia automatica non disponibile: seleziona il testo e copialo a mano.');
    }
});
