#!/usr/bin/env bash
set -euo pipefail
umask 077

domain=biometrico.unap.edu.pe
server_ip=10.1.20.16
mode=automatico
case "${1:-}" in
  "") ;;
  --certificado)
    [[ $# -eq 3 ]] || { echo "Uso: bash desplegar.sh --certificado cadena.pem clave.pem" >&2; exit 2; }
    mode=certificado
    certificate=$(realpath -- "$2")
    certificate_key=$(realpath -- "$3")
    [[ -r "$certificate" && -r "$certificate_key" ]] || { echo "No se puede leer el certificado o la clave." >&2; exit 2; }
    ;;
  --proxy-institucional)
    [[ $# -eq 1 ]] || exit 2
    mode=proxy
    ;;
  --carpeta)
    [[ $# -eq 1 ]] || exit 2
    mode=carpeta
    ;;
  *) echo "Uso: bash desplegar.sh [--carpeta | --certificado cadena.pem clave.pem | --proxy-institucional]" >&2; exit 2 ;;
esac

cd -- "$(dirname -- "${BASH_SOURCE[0]}")/biometric-api"
for tool in docker openssl curl; do
  command -v "$tool" >/dev/null || { echo "Falta $tool en el servidor." >&2; exit 1; }
done
docker compose version >/dev/null
docker info >/dev/null
if command -v ip >/dev/null && ! ip -o -4 addr show | awk -v address="$server_ip" '
  { split($4, parts, "/"); if (parts[1] == address) found=1 } END { exit !found }'; then
  echo "Ejecuta este script en el servidor con la IP $server_ip." >&2
  exit 1
fi
[[ -s distribucion/AdmisionBiometrica-win-x86.zip ]] || {
  echo "Falta el ZIP de Windows en biometric-api/distribucion." >&2
  exit 1
}
[[ -s sourceafis/jars/sourceafis-3.14.0.jar ]] || {
  echo "Faltan los JAR de SourceAFIS en el clon." >&2
  exit 1
}

mkdir -p .deploy/tls
env_file=.env.produccion
if [[ ! -f "$env_file" ]]; then
  temporary=$(mktemp .env.produccion.XXXXXX)
  trap 'rm -f -- "$temporary"' EXIT
  {
    for key in MYSQL_PASSWORD SECRET_KEY ADMIN_API_KEY BIOMETRIC_LOOKUP_TOKEN; do
      printf '%s=%s\n' "$key" "$(openssl rand -hex 32)"
    done
    printf 'DEPLOY_IP=%s\n' "$server_ip"
    printf 'DESKTOP_API_URL=https://%s\n' "$domain"
    printf 'PORTAL_SECURE_COOKIE=true\n'
  } > "$temporary"
  if ! ln -- "$temporary" "$env_file"; then
    [[ -f "$env_file" ]] || exit 1
  fi
  rm -f -- "$temporary"
  trap - EXIT
fi

compose=(docker compose --project-name biometrico-huellas --env-file "$env_file" -f compose.yaml)
if [[ "$mode" == carpeta ]]; then
  export BIOMETRIC_BIND=127.0.0.1 BIOMETRIC_PORT=8083 BIOMETRIC_ROOT_PATH=/biometrico/huellas
  export DESKTOP_API_URL="https://$domain/biometrico/huellas"
elif [[ "$mode" == proxy ]]; then
  export BIOMETRIC_BIND="$server_ip"
  echo "El proxy institucional debe enviar https://$domain a http://$server_ip:8080."
else
  export BIOMETRIC_BIND=127.0.0.1
  compose+=(-f compose.https.yaml)
  tls_directive=
  if [[ "$mode" == certificado ]]; then
    openssl x509 -in "$certificate" -noout -checkhost "$domain" >/dev/null
    openssl x509 -in "$certificate" -noout -checkend 0 >/dev/null
    certificate_public=$(openssl x509 -in "$certificate" -noout -pubkey)
    key_public=$(openssl pkey -in "$certificate_key" -passin pass: -pubout)
    [[ "$certificate_public" == "$key_public" ]] || { echo "La clave no corresponde al certificado." >&2; exit 1; }
    install -m 600 -- "$certificate" .deploy/tls/cadena.pem
    install -m 600 -- "$certificate_key" .deploy/tls/clave.pem
    tls_directive='tls /etc/caddy/tls/cadena.pem /etc/caddy/tls/clave.pem'
  elif [[ -s .deploy/tls/cadena.pem && -s .deploy/tls/clave.pem ]]; then
    tls_directive='tls /etc/caddy/tls/cadena.pem /etc/caddy/tls/clave.pem'
  fi
  cat > .deploy/Caddyfile <<EOF
$domain {
    $tls_directive
    @inicio path /
    redir @inicio /portal/ 302
    reverse_proxy api:8080
}
EOF
fi

"${compose[@]}" config --quiet
"${compose[@]}" up -d --build --remove-orphans --wait --wait-timeout 300
if [[ "$mode" == carpeta ]]; then
  "${compose[@]}" ps
  portal=$(curl --fail --silent --show-error --max-time 10 "https://$domain/biometrico/huellas/portal/") || portal=
  if [[ "$portal" != *'id="workspace"'* ]]; then
    echo "La API está lista en 127.0.0.1:8083. Falta la ruta /biometrico/huellas/ en Nginx." >&2
    echo "Consulta biometric-api/nginx/huellas-carpeta.conf. No habilites otro sitio para el mismo dominio." >&2
    exit 1
  fi
  echo "Portal disponible en https://$domain/biometrico/huellas/portal/"
  exit 0
fi
if [[ "$mode" != proxy ]]; then
  "${compose[@]}" exec -T https caddy reload --config /etc/caddy/Caddyfile
fi

resolve=()
if [[ "$mode" != proxy ]]; then
  resolve=(--resolve "$domain:443:$server_ip")
fi
if ! curl --fail --silent --show-error --max-time 10 --retry 12 --retry-all-errors --retry-delay 5 \
    "${resolve[@]}" "https://$domain/portal/" --output /dev/null; then
  echo "La API está levantada, pero no pude verificar el portal por HTTPS." >&2
  echo "Revisa el proxy institucional, el reenvío TCP 80/443 o el certificado del dominio." >&2
  exit 1
fi
"${compose[@]}" ps
echo "Portal disponible en https://$domain/portal/"
echo "Los secretos de producción quedan en biometric-api/$env_file."
