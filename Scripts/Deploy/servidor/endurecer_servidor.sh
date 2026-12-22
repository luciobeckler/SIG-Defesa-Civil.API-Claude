#!/usr/bin/env bash
#
# Atualiza o sistema operacional e endurece o SSH do servidor da Defesa Civil.
#
#   sudo bash endurecer_servidor.sh              # atualiza e endurece; NÃO reinicia
#   sudo bash endurecer_servidor.sh --reiniciar  # idem, e reinicia em 1 minuto
#
# Exige sudo — por isso não roda sozinho: quem executa digita a própria senha.
# Rodar fora do expediente: o reinício tira o sistema do ar por 2–5 minutos.
# Os contêineres têm restart: always e voltam sozinhos depois do reinício.
#
# O que faz:
#   1. confere que a conta que chamou o sudo entra por CHAVE SSH — sem isso,
#      desligar a senha trancaria essa pessoa fora do servidor; o script para;
#   2. apt update + upgrade não interativo (mantém configurações locais);
#   3. SSH: desliga login por senha e por teclado interativo e o login direto
#      de root, num arquivo próprio em sshd_config.d (fácil de desfazer);
#      testa com `sshd -t` antes e usa reload, que não derruba sessões abertas;
#   4. diz se o kernel novo pede reinício (e reinicia só com --reiniciar).
#
# Antes de fechar a sessão atual, ABRA OUTRA e confirme que entra. Se não
# entrar, desfaça na sessão que continua aberta:
#   sudo rm /etc/ssh/sshd_config.d/10-sig-endurecimento.conf && sudo systemctl reload ssh
set -euo pipefail

REINICIAR=0; [ "${1:-}" = "--reiniciar" ] && REINICIAR=1
DROPIN=/etc/ssh/sshd_config.d/10-sig-endurecimento.conf
etapa() { printf '\n\033[1m── %s\033[0m\n' "$1"; }

[ "$(id -u)" = 0 ] || { echo "Rode com sudo."; exit 1; }
QUEM="${SUDO_USER:-}"
[ -n "$QUEM" ] && [ "$QUEM" != root ] || { echo "Chame com sudo a partir da sua conta (não como root direto)."; exit 1; }

etapa "1/4  Conferindo que $QUEM entra por chave SSH"
CHAVES="$(getent passwd "$QUEM" | cut -d: -f6)/.ssh/authorized_keys"
if [ ! -s "$CHAVES" ] || ! grep -qE '^(ssh-|ecdsa-|sk-)' "$CHAVES"; then
  echo "  $QUEM não tem chave em $CHAVES."
  echo "  Desligar a senha agora trancaria essa conta fora. Cadastre a chave e rode de novo."
  exit 1
fi
echo "  ok  $(grep -cE '^(ssh-|ecdsa-|sk-)' "$CHAVES") chave(s) cadastrada(s)"
echo "  Atenção: qualquer OUTRA conta que entre só por senha também perde o acesso."

etapa "2/4  Atualizando pacotes"
export DEBIAN_FRONTEND=noninteractive
apt-get update -q
apt-get -y -q -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold upgrade
echo "  ok  sistema atualizado"

etapa "3/4  Endurecendo o SSH"
cat > "$DROPIN" <<'CONF'
# Endurecimento do SSH — SIG Defesa Civil (endurecer_servidor.sh).
# Desfazer: remover este arquivo e `systemctl reload ssh`.
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitRootLogin no
CONF
chmod 644 "$DROPIN"
if sshd -t; then
  systemctl reload ssh 2>/dev/null || systemctl reload sshd
  echo "  ok  login só por chave; sessões abertas continuam"
  sshd -T 2>/dev/null | grep -E '^(passwordauthentication|kbdinteractiveauthentication|permitrootlogin) ' | sed 's/^/      /'
else
  rm -f "$DROPIN"
  echo "  ERRO: configuração reprovada pelo sshd -t — desfeito, nada mudou."
  exit 1
fi

etapa "4/4  Reinício"
if [ -f /var/run/reboot-required ]; then
  echo "  O kernel/bibliotecas novos só valem após reiniciar."
  if [ "$REINICIAR" = 1 ]; then
    shutdown -r +1 "Reinicio para aplicar atualizacoes de seguranca (SIG Defesa Civil)"
    echo "  Reinício agendado para daqui a 1 minuto (cancelar: sudo shutdown -c)."
  else
    echo "  Rode de novo com --reiniciar fora do expediente, ou: sudo reboot"
  fi
else
  echo "  Nenhum reinício pendente."
fi

printf '\n\033[1mFeito. ABRA OUTRA SESSÃO SSH e confirme que entra antes de fechar esta.\033[0m\n'
