// Questionario Revolut per la landing del negozio (decisione 8): sostituisce lo shortcode [consulens_revolut_questionnaire]
// del plugin, con lo stesso aspetto e le stesse classi. Si incorpora con un widget HTML di Elementor:
//   <script src="https://PORTALE/js/questionario-revolut.js" data-assistenza="https://…/contatti" defer></script>
// Il portale verifica il codice e dice quale prova spetta; carrello, codice e checkout li fa questo script con le Store
// API di WooCommerce, nella pagina del negozio. Testi modificabili con data-titolo, data-apertura, data-pulsante, data-nota;
// data-checkout (predefinito /checkout/), data-negozio (predefinito: il sito della pagina), data-contenitore (id di un
// elemento in cui disegnarlo; senza, compare al posto dello script).
(() => {
    const script = document.currentScript;
    if (!script) return;
    const portale = new URL(script.src).origin;
    const d = script.dataset;
    const testi = {
        titolo: d.titolo || '{mesi} mesi di {regime}{apertura}',
        apertura: d.apertura ?? ' + Apertura Partita IVA',
        pulsante: d.pulsante || 'ATTIVA PROVA GRATUITA',
        nota: d.nota ?? 'La prova gratuita partirà dal momento che finalizzi il checkout.',
    };
    const negozio = (d.negozio || location.origin).replace(/\/$/, '');
    const checkout = d.checkout || '/checkout/';
    const id = 'cpc-questionnaire-' + Math.random().toString(36).slice(2, 8);

    const requisiti = [
        ['Limite ricavi e compensi:', 'Non superiori a <strong>85.000 €</strong>.'],
        ['Spese per lavoro accessorio/dipendente/collaboratori:', 'Non superiori a <strong>20.000 € lordi</strong>.'],
        ['Reddito lordo da lavoro dipendente o assimilati:', "Non superiori a <strong>35.000 €</strong> nell'anno precedente (rilevante se il rapporto di lavoro è ancora in corso)"],
    ].map(([t, v]) => `<span class="cpc-requirement"><strong>${t}</strong> ${v}</span>`).join('');

    const radice = document.createElement('section');
    radice.id = id;
    radice.className = 'cpc-questionnaire';
    radice.setAttribute('aria-label', 'Inizia la prova Revolut');
    radice.innerHTML = `
 <form novalidate>
  <fieldset><legend>1. Hai già Partita IVA?</legend><label><input type="radio" name="need" value="switch" required> Ho già Partita IVA</label><label><input type="radio" name="need" value="opening" required> Voglio aprire Partita IVA</label></fieldset>
  <fieldset class="cpc-opening" hidden disabled><legend>2. In quale regime vuoi operare?</legend>
   <label><input type="radio" name="selection" value="forfettario" aria-label="Regime Forfettario" aria-describedby="${id}-forfettario" required><span><strong>Regime Forfettario</strong><span class="cpc-requirements" id="${id}-forfettario">${requisiti}</span></span></label>
   <label><input type="radio" name="selection" value="semplificato" aria-label="Regime Semplificato" required><span><strong>Regime Semplificato</strong></span></label>
  </fieldset>
  <fieldset class="cpc-switch" hidden disabled><legend>2. Qual è il tuo regime fiscale attuale?</legend><label><input type="radio" name="selection" value="forfettario" required> Regime Forfettario</label><label><input type="radio" name="selection" value="semplificato" required> Regime Semplificato</label><label><input type="radio" name="selection" value="ordinario" required> Regime Ordinario</label></fieldset>
  <label class="cpc-code-label">3. Il tuo codice Revolut<input name="code" type="text" required maxlength="40" autocomplete="off" autocapitalize="characters" spellcheck="false" placeholder="Codice ricevuto via email"></label>
  <button type="submit">Scopri la prova gratuita</button>
 </form>
 <div class="cpc-result" aria-live="polite" tabindex="-1" hidden><h3 class="cpc-result-title">La tua prova gratuita</h3><div class="cpc-checkout-action"></div><p class="cpc-checkout-note" hidden></p><a class="cpc-help" hidden>Richiedi assistenza</a></div>`;

    if (!document.getElementById('cpc-questionnaire-stile')) {
        const stile = document.createElement('style');
        stile.id = 'cpc-questionnaire-stile';
        stile.textContent = `.cpc-questionnaire{max-width:760px;margin:32px auto;padding:clamp(20px,4vw,40px);border:1px solid #d7e3f1;border-radius:24px;background:#fff;color:#263a55;font-family:inherit;box-sizing:border-box}.cpc-questionnaire p{line-height:1.6}.cpc-questionnaire fieldset{padding:0;border:0;margin:28px 0}.cpc-questionnaire legend,.cpc-code-label{font-weight:600;font-size:18px}.cpc-questionnaire fieldset label{display:flex;align-items:center;gap:12px;border:1px solid #cbd8e8;border-radius:12px;padding:16px;margin-top:12px;cursor:pointer}.cpc-questionnaire fieldset label:has(input:checked){border-color:#2968ff;background:#f0f5ff}.cpc-questionnaire fieldset label>span{min-width:0}.cpc-questionnaire .cpc-requirements{display:block;font-size:14px;font-weight:400;line-height:1.6;margin-top:8px;color:#526783}.cpc-questionnaire .cpc-requirement{display:block;position:relative;padding-left:16px;margin-top:8px}.cpc-questionnaire .cpc-requirement::before{content:"•";position:absolute;left:0}.cpc-questionnaire .cpc-opening label{align-items:flex-start}.cpc-questionnaire .cpc-opening input[type=radio]{margin-top:3px}.cpc-questionnaire input[type=radio]{accent-color:#2968ff;width:20px;height:20px;flex-shrink:0}.cpc-code-label{display:block}.cpc-questionnaire input[type=text]{display:block;box-sizing:border-box;width:100%;margin-top:12px;padding:16px;border:1px solid #cbd8e8;border-radius:12px;font:inherit;text-transform:uppercase}.cpc-questionnaire input[name=code]::placeholder{font-size:14px;text-transform:none}.cpc-questionnaire button,.cpc-questionnaire .cpc-start,.cpc-questionnaire .cpc-help{display:inline-block;box-sizing:border-box;padding:15px 22px;border:0;border-radius:12px;background:#2968ff;color:#fff;font:inherit;font-weight:600;text-decoration:none;cursor:pointer}.cpc-questionnaire [hidden]{display:none!important}.cpc-questionnaire button:disabled{opacity:.6;cursor:wait}.cpc-questionnaire :focus-visible{outline:3px solid #2968ff;outline-offset:4px}.cpc-checkout-action{margin-top:16px}.cpc-questionnaire .cpc-start{display:inline-flex;align-items:center;justify-content:center;min-height:50px;white-space:normal;text-align:center;background:#1d2d44!important;color:#fff!important}.cpc-questionnaire .cpc-start:hover,.cpc-questionnaire .cpc-start:focus{background:#142033!important}.cpc-result{margin-top:24px;padding:20px;background:#f0f5ff;border:1px solid #758cab;border-radius:16px}.cpc-questionnaire .cpc-result:focus-visible{outline:2px solid #758cab;outline-offset:2px}.cpc-questionnaire .cpc-result-title{display:block!important;margin:0 0 16px!important;color:#1d2d44;font-family:inherit;font-size:24px;font-weight:700;line-height:1.3}.cpc-questionnaire .cpc-checkout-note{font-size:14px;line-height:1.6;margin:14px 0 0;color:#526783}.cpc-questionnaire .cpc-error{color:#a3261b}@media(max-width:480px){.cpc-questionnaire button,.cpc-questionnaire .cpc-start,.cpc-questionnaire .cpc-help{width:100%;text-align:center}}`;
        document.head.appendChild(stile);
    }
    const contenitore = d.contenitore && document.getElementById(d.contenitore);
    if (contenitore) contenitore.replaceChildren(radice); else script.after(radice);

    const form = radice.querySelector('form');
    const risultato = radice.querySelector('.cpc-result');
    const titolo = risultato.querySelector('.cpc-result-title');
    const azione = risultato.querySelector('.cpc-checkout-action');
    const nota = risultato.querySelector('.cpc-checkout-note');
    const aiuto = risultato.querySelector('.cpc-help');
    const invia = form.querySelector('button');
    if (d.assistenza) aiuto.href = d.assistenza;
    nota.textContent = testi.nota;

    // Un link con ?revolut_code= (come quelli del plugin) precompila il codice, che poi sparisce dall'indirizzo.
    const parametri = new URLSearchParams(location.search);
    if (parametri.get('revolut_code')) {
        form.elements.code.value = parametri.get('revolut_code').slice(0, 40);
        parametri.delete('revolut_code');
        history.replaceState(null, '', location.pathname + (parametri.size ? '?' + parametri : '') + location.hash);
    }

    const testoSemplice = html => new DOMParser().parseFromString(String(html || ''), 'text/html').body.textContent.trim();
    const mostra = (testo, errore) => {
        titolo.textContent = testo;
        titolo.classList.toggle('cpc-error', !!errore);
        risultato.hidden = false;
        risultato.focus();
    };
    let richiesta = null;
    const azzera = () => {
        richiesta?.abort();
        invia.disabled = false;
        invia.textContent = 'Scopri la prova gratuita';
        risultato.hidden = true;
        azione.replaceChildren();
        nota.hidden = true;
        aiuto.hidden = true;
    };
    form.addEventListener('input', azzera);
    form.addEventListener('change', e => {
        if (e.target.name !== 'need') return;
        for (const [selettore, valore] of [['.cpc-opening', 'opening'], ['.cpc-switch', 'switch']]) {
            const gruppo = radice.querySelector(selettore);
            gruppo.disabled = gruppo.hidden = e.target.value !== valore;
            gruppo.querySelectorAll('input').forEach(i => { i.checked = false; });
        }
    });

    // Store API del negozio, con il nonce che il negozio dà alla prima lettura del carrello.
    let nonce = null;
    const store = async (metodo, percorso, corpo) => {
        const intestazioni = { 'Content-Type': 'application/json' };
        if (nonce) intestazioni.Nonce = nonce;
        const r = await fetch(`${negozio}/wp-json/wc/store/v1/${percorso}`, {
            method: metodo, headers: intestazioni, body: corpo ? JSON.stringify(corpo) : undefined, credentials: 'same-origin', cache: 'no-store',
        });
        nonce = r.headers.get('Nonce') || nonce;
        const dati = await r.json().catch(() => ({}));
        if (!r.ok) throw new Error(testoSemplice(dati.message) || 'Operazione non riuscita. Riprova.');
        return dati;
    };

    // Come il plugin: nel carrello solo la prova scelta, nessun altro coupon, totale a 0 €; poi il checkout.
    const attiva = async (prova, pulsante) => {
        pulsante.disabled = true;
        const testo = pulsante.textContent;
        pulsante.textContent = 'Preparazione del checkout…';
        try {
            let carrello = await store('GET', 'cart');
            const righe = carrello.items || [];
            if (righe.length > 1 || righe.some(r => r.id !== prova.productId || r.quantity !== 1))
                throw new Error('Il carrello contiene altri prodotti. Per attivare la prova, lascia nel carrello solo il prodotto Revolut selezionato.');
            const codice = prova.code.toLowerCase();
            if ((carrello.coupons || []).some(c => c.code.toLowerCase() !== codice))
                throw new Error('Rimuovi gli altri coupon dal carrello prima di attivare la prova Revolut.');
            if (righe.length === 0) carrello = await store('POST', 'cart/add-item', { id: prova.productId, quantity: 1 });
            if (!(carrello.coupons || []).some(c => c.code.toLowerCase() === codice)) carrello = await store('POST', 'cart/apply-coupon', { code: prova.code });
            if (Number(carrello.totals?.total_price ?? 1) !== 0)
                throw new Error('Il totale della prova deve essere 0€. Contatta Consulens prima di procedere.');
            location.href = checkout;
        } catch (errore) {
            pulsante.disabled = false;
            pulsante.textContent = testo;
            mostra(errore instanceof TypeError ? 'Negozio non raggiungibile in questo momento. Riprova tra poco.' : errore.message, true);
        }
    };

    form.addEventListener('submit', async e => {
        e.preventDefault();
        azzera();
        const dati = new FormData(form);
        if (!dati.get('need') || !dati.get('selection') || !String(dati.get('code') || '').trim()) {
            mostra('Completa le risposte prima di continuare.', true);
            return;
        }
        richiesta = new AbortController();
        const corrente = richiesta;
        invia.disabled = true;
        invia.textContent = 'Verifica in corso…';
        try {
            const r = await fetch(`${portale}/api/questionario-revolut`, {
                method: 'POST', headers: { 'Content-Type': 'application/json' }, credentials: 'omit', cache: 'no-store', signal: corrente.signal,
                body: JSON.stringify({ code: String(dati.get('code')).trim(), need: dati.get('need'), selection: dati.get('selection') }),
            });
            const testo = await r.text();
            let esito;
            try { esito = JSON.parse(testo); } catch { esito = { message: testo }; }
            if (!r.ok) throw new Error(esito.message || 'Verifica non riuscita. Riprova.');
            if (esito.assistance) {
                mostra(esito.message);
                if (aiuto.getAttribute('href')) aiuto.hidden = false;
                return;
            }
            titolo.textContent = testi.titolo.replaceAll('{mesi}', String(esito.months)).replaceAll('{regime}', esito.regimeTitle)
                .replaceAll('{apertura}', esito.opening ? testi.apertura : '');
            const pulsante = document.createElement('button');
            pulsante.type = 'button';
            pulsante.className = 'cpc-start';
            pulsante.textContent = testi.pulsante;
            // Come prima: il tema della landing non deve poterlo nascondere.
            for (const [k, v] of [['display', 'inline-flex'], ['visibility', 'visible'], ['opacity', '1']]) pulsante.style.setProperty(k, v, 'important');
            pulsante.addEventListener('click', () => attiva(esito, pulsante));
            azione.replaceChildren(pulsante);
            nota.hidden = !testi.nota;
            titolo.classList.remove('cpc-error');
            risultato.hidden = false;
            risultato.focus();
        } catch (errore) {
            if (errore.name !== 'AbortError')
                mostra(errore instanceof TypeError ? 'Verifica non disponibile in questo momento. Riprova tra poco.' : errore.message || 'Verifica non riuscita. Riprova.', true);
        } finally {
            if (richiesta === corrente) { invia.disabled = false; invia.textContent = 'Scopri la prova gratuita'; }
        }
    });
})();
