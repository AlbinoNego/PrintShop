// PrintShop — site.js
// Utilitários globais

// Formatação de moeda BRL
function formatBRL(value) {
    return new Intl.NumberFormat('pt-BR', { style: 'currency', currency: 'BRL' }).format(value);
}

// Máscara de telefone
document.addEventListener('DOMContentLoaded', () => {
    // Menu recolhível no celular
    const navToggle = document.getElementById('navToggle');
    const navLinks = document.getElementById('navLinks');
    if (navToggle && navLinks) {
        navToggle.addEventListener('click', () => {
            const open = navLinks.classList.toggle('open');
            navToggle.setAttribute('aria-expanded', open ? 'true' : 'false');
        });
    }

    const phoneInput = document.getElementById('customerPhone');
    if (phoneInput) {
        phoneInput.addEventListener('input', (e) => {
            let v = e.target.value.replace(/\D/g, '').slice(0, 11);
            if (v.length > 6) v = `(${v.slice(0,2)}) ${v.slice(2,7)}-${v.slice(7)}`;
            else if (v.length > 2) v = `(${v.slice(0,2)}) ${v.slice(2)}`;
            else if (v.length > 0) v = `(${v}`;
            e.target.value = v;
        });
    }
});

// Atualização automática das telas do admin; a escolha fica salva neste navegador.
document.addEventListener('DOMContentLoaded', () => {
    const toggle = document.getElementById('autoRefreshOn');
    const seconds = document.getElementById('autoRefreshSeconds');
    if (!toggle || !seconds) return;

    const clamp = value => Math.min(3600, Math.max(5, parseInt(value, 10) || 30));
    toggle.checked = localStorage.getItem('autoRefreshOn') === 'true';
    seconds.value = clamp(localStorage.getItem('autoRefreshSeconds'));
    let timer;

    // Não recarrega enquanto há algo sendo digitado ou escolhido.
    const busy = () => ['INPUT', 'SELECT', 'TEXTAREA'].includes(document.activeElement?.tagName)
        && document.activeElement !== toggle
        || [...document.querySelectorAll('main input[type="text"], main input:not([type])')]
            .some(input => input.value !== input.defaultValue);

    const schedule = () => {
        clearTimeout(timer);
        if (!toggle.checked) return;
        timer = setTimeout(() => busy() ? schedule() : location.reload(), clamp(seconds.value) * 1000);
    };

    const save = () => {
        seconds.value = clamp(seconds.value);
        localStorage.setItem('autoRefreshOn', toggle.checked);
        localStorage.setItem('autoRefreshSeconds', seconds.value);
        schedule();
    };

    toggle.addEventListener('change', () => { save(); toggle.blur(); });
    seconds.addEventListener('change', () => { save(); seconds.blur(); });
    schedule();
});
