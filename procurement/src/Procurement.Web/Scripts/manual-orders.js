/* "Handmatig te bestellen" (web, 30 nov 2026): POs in MAX that aren't at the supplier yet. Webshop:
   download the upload file and open the site; e-mail: send the PO from MAX; then "Geplaatst" with the
   supplier's order number (goes to MAX) and, when known, the confirmed delivery date. */
(function (P) {
    'use strict';
    function url(action) { return P.appRoot + 'ManualOrders/' + action; }
    var buttons = ['bt_refresh', 'bt_upload', 'bt_webshop', 'bt_placed', 'bt_cancel'].map(function (id) { return document.getElementById(id); });
    var status = new P.Status(document.getElementById('status'), buttons);

    var grid = new P.Grid(document.getElementById('grid_manual'), {
        id: 'manualorders',
        emptyText: 'Niets handmatig te bestellen.',
        rowClass: function (row) { return row.Note && row.Note.indexOf('mislukt') >= 0 ? 'deviates' : ''; },
        columns: [
            { key: 'Id', hidden: true },
            { key: 'Supplier', header: 'Supplier', width: 95 },
            { key: 'ErpPoNumber', header: 'ErpPoNumber', width: 95 },
            { key: 'OrderMethod', header: 'Bestelmethode', width: 95 },
            { key: 'CreatedAt', header: 'CreatedAt', width: 125, type: 'dateTime' },
            { key: 'Lines', header: 'Lines', width: 50, type: 'integer' },
            { key: 'OrderTotal', header: 'OrderTotal', width: 100, type: 'money' },
            { key: 'Currency', header: 'Currency', width: 65 },
            { key: 'Note', header: 'Wat te doen', width: 520 }
        ]
    });

    function load() {
        return P.request('GET', url('List')).then(function (result) {
            grid.setRows(result.rows);
            status.set(result.status);
        });
    }

    function current() {
        var row = grid.currentRow();
        if (!row) status.set('Selecteer eerst een order.', 'error');
        return row;
    }

    document.getElementById('bt_refresh').addEventListener('click', function () { status.run('Laden...', load); });

    document.getElementById('bt_upload').addEventListener('click', function () {
        var row = current();
        if (!row) return;
        // A plain download: the browser saves "<SUPPLIER>-<PO>.csv" (symbol;aantal per regel).
        window.location.href = url('UploadFile') + '?orderId=' + encodeURIComponent(row.Id);
        status.set('Uploadbestand voor ' + row.ErpPoNumber + ' gedownload.');
    });

    document.getElementById('bt_webshop').addEventListener('click', function () {
        var row = current();
        if (!row) return;
        if (!row.WebshopUrl) { status.set('Geen webshop-URL voor ' + row.Supplier + '; vul die in bij Settings > Suppliers (OrderWebshopUrl).', 'error'); return; }
        window.open(row.WebshopUrl, '_blank', 'noopener');
    });

    function field(form, caption, type, value, maxLength) {
        var label = document.createElement('label');
        var span = document.createElement('span');
        span.textContent = caption;
        var input = document.createElement('input');
        input.type = type;
        if (maxLength) input.maxLength = maxLength;
        if (value) input.value = value;
        label.appendChild(span);
        label.appendChild(input);
        form.appendChild(label);
        return input;
    }

    document.getElementById('bt_placed').addEventListener('click', function () {
        var row = current();
        if (!row) return;
        var form = document.createElement('div');
        form.className = 'dialog-form';
        form.style.maxWidth = '520px';
        var info = document.createElement('p');
        info.textContent = row.Supplier + ' ' + row.ErpPoNumber + ': het ordernummer gaat naar MAX (Purchase_Order_Code.CONFRM_16). ' +
            'Met een bevestigde leverdatum telt de order als bevestigd en krijgen de regels in MAX die datum.';
        form.appendChild(info);
        var number = field(form, 'Ordernummer leverancier', 'text', '', 15);
        var date = field(form, 'Bevestigde leverdatum', 'date', '');
        P.dialog({
            title: 'Geplaatst',
            content: form,
            okText: 'Opslaan',
            canOk: function () { return number.value.trim().length > 0; },
            onShown: function () { number.focus(); }
        }).then(function (ok) {
            if (!ok) return;
            status.run('Opslaan...', function () {
                return P.request('POST', url('Placed'), {
                    orderId: row.Id,
                    supplierOrderNumber: number.value.trim(),
                    confirmedDeliveryDate: date.value || null
                }).then(function (result) { return load().then(function () { status.set(result.status); }); });
            });
        });
    });

    document.getElementById('bt_cancel').addEventListener('click', function () {
        var row = current();
        if (!row) return;
        P.confirm('Annuleren', row.Supplier + ' ' + row.ErpPoNumber + ' wordt niet besteld en verdwijnt van deze lijst.\n\n' +
            'De inkooporder blijft in MAX staan; verwijder hem daar zelf als hij niet nodig is.', 'Annuleren').then(function (ok) {
            if (!ok) return;
            status.run('Annuleren...', function () {
                return P.request('POST', url('Cancel'), { orderId: row.Id }).then(function (result) {
                    return load().then(function () { status.set(result.status); });
                });
            });
        });
    });

    status.run('Laden...', load);
})(window.Procurement);
