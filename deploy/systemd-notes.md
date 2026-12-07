# Notas de systemd para el relay

El relay se ejecuta con Docker Compose (`deploy/docker-compose.relay.yml`), con `restart: unless-stopped`.
Docker ya arranca el contenedor al iniciar el servidor, así que no hace falta una unidad propia.
Si se prefiere que systemd controle el ciclo de vida del Compose (arranque ordenado tras la red y Docker),
esta unidad es suficiente:

```ini
# /etc/systemd/system/sageconnected-relay.service
[Unit]
Description=SageConnected Relay (Docker Compose)
Requires=docker.service
After=docker.service network-online.target
Wants=network-online.target

[Service]
Type=oneshot
RemainAfterExit=yes
WorkingDirectory=/opt/sageconnected-relay/deploy
# El fichero .env (permisos 600, propietario root) contiene RELAY_ADMIN_TOKEN=...
EnvironmentFile=/opt/sageconnected-relay/deploy/.env
ExecStart=/usr/bin/docker compose -f docker-compose.relay.yml up -d
ExecStop=/usr/bin/docker compose -f docker-compose.relay.yml down
TimeoutStartSec=120

[Install]
WantedBy=multi-user.target
```

```bash
sudo systemctl daemon-reload
sudo systemctl enable --now sageconnected-relay
journalctl -u sageconnected-relay        # arranque/parada del Compose
docker logs -f sageconnected-relay        # logs JSON del relay
```

## Renovación del certificado

Certbot instala su propio temporizador (`systemctl list-timers | grep certbot`). Tras renovar hay que
recargar Nginx; añada un *deploy hook*:

```bash
echo -e '#!/bin/sh\nsystemctl reload nginx' | sudo tee /etc/letsencrypt/renewal-hooks/deploy/reload-nginx.sh
sudo chmod +x /etc/letsencrypt/renewal-hooks/deploy/reload-nginx.sh
```

## Copia de seguridad

Todo el estado está en el volumen `relay-data` (`relay.db` y `update-manifest.json`). SQLite trabaja en
modo WAL, así que copiar solo `relay.db` en caliente puede perder los últimos cambios. Detenga el relay
unos segundos (los agentes se reconectan solos) y copie la carpeta entera:

```bash
docker stop sageconnected-relay
docker cp sageconnected-relay:/data ./relay-backup-$(date +%F)
docker start sageconnected-relay
```

Mientras el relay está detenido, SageConnected Online no llega a ningún cliente: hágalo fuera del horario de uso.
