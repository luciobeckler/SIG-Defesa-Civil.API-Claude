#!/usr/bin/env bash
#
# Emite o certificado HTTPS de defesacivil.sabara.mg.gov.br. NÃO liga o HTTPS.
#
#   bash Scripts/Deploy/emitir_certificado.sh --homologacao   # ensaio, primeiro
#   bash Scripts/Deploy/emitir_certificado.sh                  # emissão real
#
# Roda na máquina de desenvolvimento e comanda o servidor por SSH (túnel
# WireGuard PREFEITURA ativo). Não altera nada do que está no ar: produz o par
# em ~/acme/saida no servidor e o valida. Quem liga o HTTPS é o ativar_https.sh.
#
# Como funciona a validação do domínio (DNS-01 delegado):
#   O DNS de sabara.mg.gov.br fica no Microsoft 365, sem API. A TI cria UMA VEZ
#     _acme-challenge.defesacivil  CNAME  <fulldomain do acme-dns>
#   e o acme.sh publica o desafio no acme-dns pela API. Sem esse CNAME, o
#   script para na etapa 1 — antes de falar com o Let's Encrypt.
#
# Por que homologação primeiro: o Let's Encrypt limita falhas de validação por
# hora. O ambiente de testes tem limites folgados e prova o caminho inteiro
# (CNAME → acme-dns → emissão) sem gastar a cota real. O certificado de
# homologação NÃO é confiável e nunca vai ao nginx.
#
# Credenciais do acme-dns: ~/acme/acmedns.json no servidor (chmod 600), criado
# no cadastro de 03/12/2026. Nunca versionar, nunca imprimir.
set -euo pipefail

MODO="${1:-}"
DOMINIO="defesacivil.sabara.mg.gov.br"
HOST="luciobeckler@192.168.8.15"
CHAVE_SSH="$HOME/.ssh/id_ed25519_sig"
AQUI="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

case "$MODO" in
  --homologacao) CA="letsencrypt_test"; SUF="-homologacao"; FLAG_VALIDAR="--homologacao" ;;
  "")            CA="letsencrypt";      SUF="";             FLAG_VALIDAR="" ;;
  *) awk 'NR>1 && /^#/ {sub(/^# ?/, ""); print; next} NR>1 {exit}' "${BASH_SOURCE[0]}"; exit 2 ;;
esac

sr() { ssh -i "$CHAVE_SSH" -o ConnectTimeout=15 -o BatchMode=yes "$HOST" "$@"; }
etapa() { printf '\n\033[1m── %s\033[0m\n' "$1"; }

# ── 1. O CNAME da TI existe? ────────────────────────────────────────────────
etapa "1/4  Conferindo o registro DNS criado pela TI"
alvo=$(sr "python3 -c 'import json; print(json.load(open(\"/home/luciobeckler/acme/acmedns.json\"))[\"fulldomain\"])'")
encontrado=$(curl -s -m 15 "https://dns.google/resolve?name=_acme-challenge.$DOMINIO&type=CNAME" \
  | python -c "import sys,json; print(' '.join(a['data'].rstrip('.') for a in json.load(sys.stdin).get('Answer',[]) if a.get('type')==5))")
if [ "$encontrado" != "$alvo" ]; then
  echo "  O registro ainda não está no DNS (ou aponta para outro lugar)."
  echo "    esperado:   _acme-challenge.$DOMINIO  CNAME  $alvo"
  echo "    encontrado: ${encontrado:-nada}"
  echo "  Sem ele o Let's Encrypt não consegue validar o domínio. Nada foi alterado."
  exit 1
fi
echo "  ok  _acme-challenge → $alvo"

# ── 2. ~/acme no servidor ───────────────────────────────────────────────────
etapa "2/4  Preparando ~/acme no servidor"
scp -i "$CHAVE_SSH" -q "$AQUI/servidor/validar_certificado.sh" "$AQUI/servidor/renovar_certificado.sh" "$HOST:acme/"
sr "set -e; umask 077
  chmod 700 ~/acme/validar_certificado.sh ~/acme/renovar_certificado.sh
  mkdir -p ~/acme/estado$SUF ~/acme/saida$SUF
  # Credenciais no formato do --env-file do docker: a senha não aparece no ps.
  python3 - <<'PY'
import json
c = json.load(open('/home/luciobeckler/acme/acmedns.json'))
open('/home/luciobeckler/acme/acme.env', 'w').write(
    'ACMEDNS_BASE_URL=https://auth.acme-dns.io\n'
    'ACMEDNS_UPDATE_URL=https://auth.acme-dns.io/update\n'
    f\"ACMEDNS_USERNAME={c['username']}\n\"
    f\"ACMEDNS_PASSWORD={c['password']}\n\"
    f\"ACMEDNS_SUBDOMAIN={c['subdomain']}\n\")
PY
  chmod 600 ~/acme/acme.env
  echo '  ok  scripts, pastas e credenciais no lugar'"

# ── 3. Emissão ──────────────────────────────────────────────────────────────
etapa "3/4  Emitindo ($CA)"
# --server explícito: a CA padrão desta versão do acme.sh é a ZeroSSL, e as
#   raízes embutidas no APK são as do Let's Encrypt.
# --keylength 2048: RSA. O padrão do acme.sh é ECDSA, cuja cadeia passa pela
#   ISRG Root X2; RSA fecha direto na X1, a raiz de compatibilidade mais ampla.
# Código 2 do acme.sh = já existe certificado válido e ainda não é hora de
#   renovar. Não é erro.
sr "IMG=\$(cat ~/acme/imagem.txt)
  rc=0
  docker run --rm --user \$(id -u):\$(id -g) --env-file ~/acme/acme.env \
    -v ~/acme/estado$SUF:/acme.sh -v ~/acme/saida$SUF:/saida \"\$IMG\" \
    --issue --server $CA --dns dns_acmedns -d $DOMINIO --keylength 2048 || rc=\$?
  if [ \$rc -ne 0 ] && [ \$rc -ne 2 ]; then echo '  ERRO na emissão (acima)'; exit 1; fi
  docker run --rm --user \$(id -u):\$(id -g) --env-file ~/acme/acme.env \
    -v ~/acme/estado$SUF:/acme.sh -v ~/acme/saida$SUF:/saida \"\$IMG\" \
    --install-cert -d $DOMINIO \
    --fullchain-file /saida/fullchain.pem --key-file /saida/privkey.pem >/dev/null
  chmod 600 ~/acme/saida$SUF/privkey.pem"

# ── 4. Validação ────────────────────────────────────────────────────────────
etapa "4/4  Validando o par emitido"
sr "~/acme/validar_certificado.sh ~/acme/saida$SUF/fullchain.pem ~/acme/saida$SUF/privkey.pem $FLAG_VALIDAR"
sr "openssl x509 -in ~/acme/saida$SUF/fullchain.pem -noout -issuer -dates | sed 's/^/      /'"

if [ -n "$SUF" ]; then
  printf '\n\033[1mEnsaio concluído: o caminho CNAME → acme-dns → emissão funciona.\033[0m\n'
  echo "Próximo: bash Scripts/Deploy/emitir_certificado.sh   (emissão real)"
else
  printf '\n\033[1mCertificado real emitido e aprovado. O HTTPS ainda NÃO está ligado.\033[0m\n'
  echo "Ligar exige aprovação do usuário: bash Scripts/Deploy/ativar_https.sh --confirmo-producao"
fi
