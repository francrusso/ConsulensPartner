// Moduli che richiedono tempo (lettura dei contratti con l'AI): <form data-attesa="Messaggio">.
// All'invio il pulsante si blocca (niente doppi invii, che con i modelli gratuiti consumano letture) e sotto compare
// l'attesa con i secondi trascorsi, finché arriva la pagina con il risultato.
(() => {
    const secondi = t => {
        const s = Math.floor((Date.now() - t) / 1000);
        return s < 60 ? `${s} s` : `${Math.floor(s / 60)} min ${String(s % 60).padStart(2, '0')} s`;
    };

    document.addEventListener('submit', e => {
        const form = e.target;
        if (!(form instanceof HTMLFormElement) || !form.hasAttribute('data-attesa')) return;
        if (form.dataset.inviato) { e.preventDefault(); return; }
        form.dataset.inviato = '1';

        const pulsante = e.submitter ?? form.querySelector('[type="submit"]');
        if (pulsante) {
            pulsante.dataset.testoOriginale = pulsante.innerHTML;
            pulsante.innerHTML = '<span class="spinner-border spinner-border-sm me-1" aria-hidden="true"></span> Lettura in corso…';
            // Disattivato dopo l'invio, così il browser manda comunque il modulo.
            setTimeout(() => { pulsante.disabled = true; }, 0);
        }

        const stato = document.createElement('div');
        stato.className = 'attesa-stato small text-body-secondary mt-2';
        stato.setAttribute('role', 'status');
        stato.setAttribute('aria-live', 'polite');
        const inizio = Date.now();
        const aggiorna = () => {
            stato.textContent = `${form.dataset.attesa} Tempo trascorso: ${secondi(inizio)}.`;
        };
        aggiorna();
        form.dataset.timer = String(setInterval(aggiorna, 1000));
        form.appendChild(stato);
    });

    // Tornando indietro dalla pagina del risultato il browser può ripresentare la pagina com'era: si rimette tutto a posto.
    window.addEventListener('pageshow', e => {
        if (!e.persisted) return;
        document.querySelectorAll('form[data-attesa][data-inviato]').forEach(form => {
            clearInterval(Number(form.dataset.timer));
            delete form.dataset.inviato;
            form.querySelectorAll('.attesa-stato').forEach(s => s.remove());
            form.querySelectorAll('[data-testo-originale]').forEach(p => {
                p.innerHTML = p.dataset.testoOriginale;
                p.disabled = false;
                delete p.dataset.testoOriginale;
            });
        });
    });
})();
