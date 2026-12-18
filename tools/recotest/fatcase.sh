#!/bin/bash
# uso: fatcase.sh <img> <tamanho>
set -e
RT="$(cd "$(dirname "$0")/../.." && pwd)/out/recotest.exe"
mkdir -p /tmp/rt
IMG=$1; rm -f $IMG; truncate -s $2 $IMG
mono "$RT" format $IMG BOOT
OFF=$(python3 -c "import struct;d=open('$IMG','rb').read(512);print(struct.unpack('<I',d[454:458])[0]*512)")
echo "mtools_skip_check=1" > /tmp/rt/mtoolsrc
export MTOOLSRC=/tmp/rt/mtoolsrc
D="$IMG@@$OFF"
mmd -i $D ::/LOGS ::/DCIM ::/DCIM/100CAM ::/Documentos\ Antigos
S=/tmp/rt/samples
mcopy -i $D $S/eventos.log $S/medicoes.csv $S/config.json $S/sistema.log.gz ::/LOGS/
mcopy -i $D $S/foto1.jpg $S/foto_grande.jpg $S/foto_prog.jpg $S/video.mp4 $S/clip.mov $S/clip.avi ::/DCIM/100CAM/
mcopy -i $D $S/laudo.docx $S/planilha.xlsx $S/apresentacao.pptx $S/documento.pdf $S/relatorio_3pag.pdf "::/Documentos Antigos/"
mcopy -i $D $S/imagem.png $S/imagem_grande.png $S/pacote.zip $S/dados.bin.gz $S/backup.tar $S/backup2.tar.gz $S/notas.txt $S/pequeno.txt ::/
# apaga arquivos soltos e uma pasta inteira
mdel -i $D ::/LOGS/eventos.log ::/LOGS/config.json ::/DCIM/100CAM/foto_grande.jpg ::/DCIM/100CAM/video.mp4 ::/imagem_grande.png ::/backup.tar ::/notas.txt
mdeltree -i $D "::/Documentos Antigos"
mdir -i $D -/ ::/ | tail -5
