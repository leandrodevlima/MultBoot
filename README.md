# MultBoot

Aplicativo Windows para preparar **vários cartões SD e pendrives ao mesmo tempo**: formata, grava imagens `.img` bit a bit e confere a gravação. Também lê cartões para `.img`, recupera arquivos e verifica a saúde do dispositivo, inclusive para detectar se ele é falsificado.

Cada leitor de cartão ou pendrive conectado vira um **slot independente**, em qualquer porta USB e sem limite de quantidade.

![Tela principal do MultBoot](docs/tela-principal.png)

## Funções

- **Formatar** no mesmo padrão do SD Card Formatter: SDSC em FAT12/16, SDHC em FAT32 e SDXC em exFAT, com rótulo configurável (padrão `BOOT`), até 2 TB.
- **Apagar tudo** (opcional): grava zeros no dispositivo inteiro antes de formatar, como o *Overwrite format*, e depois confere por amostragem.
- **Gravar imagem** `.img` a partir do setor 0, como o Win32 Disk Imager.
- **Verificar após gravar**: relê o cartão e compara byte a byte com o arquivo.
- **Modo bancada**: grava sozinho cada cartão inserido, depois de uma contagem de 3, 5 ou 10 s. Só faz isso com dispositivos de até 128 GB, e o slot fica bloqueado depois de um erro.
- **Ler cartão para `.img`**: lê o cartão inteiro ou só até o fim das partições, confere a leitura e salva o SHA-256.
- **Recuperar arquivos**: encontra arquivos apagados em FAT/exFAT e faz varredura por assinatura (logs, fotos, vídeos, documentos e arquivos compactados). Tolera setores ilegíveis e marca como PARCIAL o que não pôde ser lido por inteiro.
- **Verificar saúde**, com quatro testes:
  - teste rápido de capacidade, no estilo do ValiDrive, que preserva os dados;
  - teste de capacidade real, no estilo do f3probe, com a etapa de retirar e recolocar para driblar o cache do controlador;
  - varredura de leitura;
  - teste completo, no estilo do H2testw.

  O resultado é SAUDÁVEL, ATENÇÃO, COM DEFEITO ou FALSIFICADO, este último com a capacidade real.
- **Classificação de erros** pela causa (leitor desconectado, sem resposta, memória com defeito…) e detecção de queda geral do USB.

## Segurança

- Só aparecem leitores de cartão e dispositivos USB removíveis. O disco do Windows, os discos internos, o disco do programa e o disco onde estão as imagens nunca são listados.
- Antes de gravar, o programa trava e desmonta as unidades do cartão e confere se é o mesmo cartão. Cartão com a trava de proteção ligada é recusado.
- Iniciar uma gravação ou formatação pede confirmação, com a lista de dispositivos que serão apagados. O modo bancada pede confirmação ao ser ligado.

## Requisitos

- Windows 10 ou 11 com .NET Framework 4.8, que já vem no Windows.
- Executar como administrador, necessário para o acesso direto ao disco. O programa pede isso sozinho.

## Download

Baixe o `MultBoot.exe` na página de [Releases](../../releases). Não precisa instalar: é só executar.

O manual completo, em português, está em [LEIA-ME.txt](LEIA-ME.txt).

## Compilar

### No Windows, com o .NET SDK 8 ou mais novo

```
dotnet build MultBoot.csproj -c Release
```

O executável fica em `bin\Release\net48\MultBoot.exe`. Na primeira compilação, o SDK baixa sozinho os assemblies de referência do .NET Framework 4.8.

### No Linux, com mono e .NET SDK

```
./build.sh
```

Gera `out/MultBoot.exe`, usando os assemblies de referência do mono em `/usr/lib/mono/4.8-api`.

## Testes

Os testes automáticos cobrem formatação, gravação, verificação, recuperação e verificação de saúde. Eles rodam sobre dispositivos simulados em arquivo, sem tocar em nenhum disco real. Alguns usam o `mtools` para conferir a formatação, por isso a suíte foi feita para rodar no Linux:

```
cd tests
dotnet build -c Release
dotnet bin/Release/net8.0/Tests.dll /tmp/gsdtest
```

## Modo simulação

Para experimentar a interface sem cartões reais, copie o conteúdo da pasta `extras/` para a pasta do `MultBoot.exe` e execute `TESTE_SIMULACAO.bat`. Os leitores são simulados por arquivos na pasta `sim`:

- `leitorN.img`: leitor N com cartão (o tamanho do arquivo é a capacidade do cartão);
- `leitorN.vazio`: leitor N sem cartão.

Também estão em `extras/`:

- `DIAGNOSTICO_LEITORES.bat`: lista os leitores que o programa enxerga (só leitura);
- `COMPARAR_FORMATACAO.bat`: compara a formatação de um cartão com a do MultBoot (só leitura).

## Estrutura

```
src/Core/            acesso ao disco, formatação, gravação, verificação, saúde
src/Core/Recovery/   recuperação de arquivos (FAT/exFAT e varredura por assinatura)
src/App/             interface WinForms
tests/               testes automáticos
tools/recotest/      ferramentas de teste da recuperação (fuzzing com imagens FAT)
tools/icon/          gera o ícone do programa (src/App/MultBoot.ico)
extras/              .bat de apoio e pasta do modo simulação
```

## Licença

[MIT](LICENSE) © 2026 Leandro Barbosa de Lima
