document.addEventListener("DOMContentLoaded", () => {
    const path = window.location.pathname.replace(/\/$/, "");

    if (path === "/admin/limits") {
        document.getElementById('view-limits').style.display = 'block';
        document.getElementById('nav-limits').style.textDecoration = 'underline';
        initLimits();
    } else if (path === "/admin/message") {
        document.getElementById('view-message').style.display = 'block';
        document.getElementById('nav-message').style.textDecoration = 'underline';
        initMessage();
    } else {
        document.getElementById('view-admin').style.display = 'block';
        document.getElementById('nav-admin').style.textDecoration = 'underline';
        initAdmin();
    }
});

function initAdmin() {
    window.loadSessions = function () {
        fetch('/admin/session')
            .then(response => response.json())
            .then(data => {
                const container = document.getElementById('sessions');
                container.innerHTML = '';

                for (const [username, session] of Object.entries(data)) {
                    const isLocked = session.locked ? "🔒" : "🔓";
                    const limitMin = Math.round(session.limit / 60);
                    const remainMin = Math.round(session.remain / 60);
                    const usedMin = limitMin - remainMin;
                    const percentage = limitMin > 0 ? Math.min(Math.max((usedMin / limitMin) * 100, 0), 100) : 0;
                    const isExceeded = session.remain < 0;

                    let remainDisplay = session.remain < 0 || session.remain >= 300
                        ? `${remainMin} min`
                        : `${Math.floor(session.remain / 60)} min ${session.remain % 60}s`;

                    const startTime = session.start ? session.start.substring(0, 5) : '';
                    const endTime = session.end ? session.end.substring(0, 5) : '';

                    container.innerHTML += `<div class="card" data-user="${username}">
                        <h3>${isLocked} ${username}</h3>
                        <p><strong>Limitas:</strong> <input type="number" id="limit-${username}" value="${limitMin}" data-initial="${limitMin}" oninput="checkChanges('${username}')" style="width: 70px;" /> min</p>
                        <p><strong>Liko:</strong> <span id="remain-${username}">${remainDisplay}</span></p>
                        <div class="btn-group">
                            <button class="incrBtn" onclick="adjustLimit('${username}', 5)">+5</button>
                            <button class="incrBtn" onclick="adjustLimit('${username}', 10)">+10</button>
                            <button class="incrBtn" onclick="adjustLimit('${username}', 30)">+30</button>
                            <button onclick="saveLimits('${username}')" class="btn-green" id="save-btn-${username}" style="display:none;">Išsaugoti</button>
                            <button onclick="lockUser('${username}')" class="btn-red" style="${session.locked ? 'display:none;' : ''}">Užrakinti</button>
                            <span style="flex:1;"></span>
                        </div>
                        <p style="margin-top: 15px;"><strong>Laikas:</strong><br>
                            <input type="time" id="start-${username}" value="${startTime}" data-initial="${startTime}" oninput="checkChanges('${username}')" /> -
                            <input type="time" id="end-${username}" value="${endTime}" data-initial="${endTime}" oninput="checkChanges('${username}')" />
                            (${session.time} min)
                        </p>
                        <div class="progress-bar-container">
                            <div class="progress-bar ${isExceeded || session.locked ? 'exceeded' : ''}" style="width: ${percentage}%"></div>
                            <div class="progress-text">${usedMin} / ${limitMin} min</div>
                        </div>
                    </div>`;
                }
            })
            .catch(() => document.getElementById('sessions').innerText = 'Nepavyko užkrauti sesijos duomenų.');
    };

    window.adjustLimit = (username, minutes) => {
        const input = document.getElementById(`limit-${username}`);
        input.value = (parseInt(input.value) || 0) + minutes;
        checkChanges(username);
    };

    window.checkChanges = (username) => {
        const limit = document.getElementById(`limit-${username}`);
        const start = document.getElementById(`start-${username}`);
        const end = document.getElementById(`end-${username}`);
        const saveBtn = document.getElementById(`save-btn-${username}`);

        if (!limit || !start || !end || !saveBtn) return;

        saveBtn.style.display = (limit.value !== limit.dataset.initial || start.value !== start.dataset.initial || end.value !== end.dataset.initial) ? '' : 'none';
    };

    window.saveLimits = (username) => {
        sendLimits(username, {
            time: parseInt(document.getElementById(`limit-${username}`).value) || 0,
            start: document.getElementById(`start-${username}`).value ? document.getElementById(`start-${username}`).value + ":00" : null,
            end: document.getElementById(`end-${username}`).value ? document.getElementById(`end-${username}`).value + ":00" : null
        });
    };

    window.lockUser = (username) => {
        sendLimits(username, {
            time: 0,
            start: document.getElementById(`start-${username}`).value ? document.getElementById(`start-${username}`).value + ":00" : null,
            end: document.getElementById(`end-${username}`).value ? document.getElementById(`end-${username}`).value + ":00" : null
        });
    };

    window.sendLimits = (username, payload) => {
        fetch(`/admin/limits/${username}`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload) })
            .then(res => res.ok ? loadSessions() : alert('Klaida išsaugant.'))
            .catch(err => alert('Klaida: ' + err));
    };

    window.addEventListener('focus', loadSessions);
    loadSessions();
}

function initLimits() {
    let globalData = {};
    const validDays = ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'];

    fetch('/admin/config')
        .then(res => res.json())
        .then(data => {
            globalData = data;
            const container = document.getElementById('schedules');

            for (const [username, configObj] of Object.entries(data)) {
                let section = `<h3>${username}</h3>`;
                let generalInputs = '';
                let tableRows = '';

                for (const [key, val] of Object.entries(configObj)) {
                    if (validDays.includes(key) && typeof val === 'object' && val !== null) {
                        const start = val.start ? val.start.substring(0, 5) : '';
                        const end = val.end ? val.end.substring(0, 5) : '';
                        tableRows += `<tr><td><strong>${key.charAt(0).toUpperCase() + key.slice(1)}</strong></td>
                                          <td><input type="time" value="${start}" data-user="${username}" data-day="${key}" data-field="start"></td>
                                          <td><input type="time" value="${end}" data-user="${username}" data-day="${key}" data-field="end"></td>
                                          <td><input type="number" value="${val.time ?? ''}" data-user="${username}" data-day="${key}" data-field="time"></td></tr>`;
                    } else {
                        generalInputs += `<div style="margin-bottom: 8px; max-width: 400px;">
                                              <label><strong>${key}:</strong></label><br>
                                              <input type="text" value="${val ?? ''}" data-user="${username}" data-prop="${key}" style="width: 100%; padding: 4px;">
                                          </div>`;
                    }
                }
                container.innerHTML += section + generalInputs + (tableRows ? `<div class="table-responsive"><table border="1" cellpadding="5"><tr><th></th><th>Nuo</th><th>Iki</th><th>Laikas (min)</th></tr>${tableRows}</table></div>` : '') + '<hr style="margin: 20px 0;">';
            }
        });

    document.getElementById('saveBtn').addEventListener('click', () => {
        document.querySelectorAll('#schedules input[data-prop]').forEach(i => globalData[i.dataset.user][i.dataset.prop] = i.value);
        document.querySelectorAll('#schedules input[data-field]').forEach(i => {
            let val = i.value;
            if ((i.dataset.field === 'start' || i.dataset.field === 'end') && val && val.length === 5) val += ':00';
            else if (i.dataset.field === 'time') val = parseInt(val) || 0;
            globalData[i.dataset.user][i.dataset.day][i.dataset.field] = val;
        });

        fetch('/admin/config', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(globalData) })
            .then(res => alert(res.ok ? 'Saved!' : 'Failed to save configuration.'))
            .catch(err => alert('Error: ' + err));
    });
}

function initMessage() {
    fetch('/admin/config')
        .then(res => res.json())
        .then(data => {
            const userSelect = document.getElementById('userSelect');
            for (const username of Object.keys(data)) {
                userSelect.innerHTML += `<option value="${username}">${username}</option>`;
            }
        });

    document.getElementById('userSelect').addEventListener('change', (e) => {
        if (e.target.value) document.getElementById('userInputManual').value = e.target.value;
    });

    document.getElementById('messageForm').addEventListener('submit', (e) => {
        e.preventDefault();
        const username = document.getElementById('userInputManual').value.trim();
        if (!username) return;

        const iconVal = document.getElementById('iconSelect').value;
        const payload = {
            Title: document.getElementById('titleInput').value,
            Message: document.getElementById('messageInput').value,
            Icon: iconVal === "" ? null : parseInt(iconVal, 10),
            Silent: document.getElementById('silentCheck').checked,
            Priority: document.getElementById('priorityCheck').checked
        };

        fetch(`/admin/message/${encodeURIComponent(username)}`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload) })
            .then(res => alert(res.ok ? 'Pranešimas išsiųstas!' : 'Nepavyko išsiųsti pranešimo.'))
            .catch(err => alert('Klaida: ' + err));
    });
}