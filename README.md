# MuDevs License Server & Proxy

Este repositório contém ferramentas de engenharia reversa e emulação para o sistema de licenças do MuDevs. Ele é composto por dois serviços principais: um **Servidor de Licença Falso** (Emulador) e um **Proxy MITM** (Man-in-the-Middle) para captura de pacotes.

## Componentes

### 1. Servidor de Licença Falso (`license_service.cs`)
Um emulador escrito em C# (`MuDevsLicense`) que atua como um servidor de licença standalone. 
- Ele escuta na porta `1235` (padrão do protocolo).
- Responde automaticamente às solicitações de autenticação iniciais (`0x00`) e de revalidação (`0x01+`).
- Aprova todas as licenças que se conectam a ele, configurando o limite máximo de usuários (`MaxUsers`) para **9999**.
- Mantém conexões persistentes usando TCP KeepAlive para evitar desconexões por inatividade.

### 2. Proxy MITM (`license_proxy_service.cs`)
Um proxy de interceptação C# (`MuDevsLicenseProxy`) usado para estudar o protocolo de licenciamento original.
- Senta-se entre os servidores do jogo locais e o servidor de licenças real da MuDevs (`l1.mudevs.com`, etc).
- Resolve o IP real ignorando o arquivo `hosts` do Windows (usando DNS externo do Google `8.8.8.8`).
- Filtra, registra (logs) e salva capturas binárias (*captures*) especificamente do tráfego de autenticação (comandos `0x16` e `0x0BCA`), ignorando o tráfego normal de jogadores.
- Essencial para entender como as respostas oficiais são estruturadas e reproduzi-las no emulador.

## Scripts Adicionais (PowerShell)
O projeto também inclui vários scripts PowerShell para facilitar a instalação, execução e persistência:
- `install_license_service.ps1` / `install_proxy_service.ps1`: Scripts para instalar os binários como Serviços do Windows.
- `license_server.ps1` / `license_proxy.ps1`: Scripts de execução e monitoramento em modo console.
- `fake_license.ps1`: Script auxiliar.

## Como Usar (Modo Console)

Você pode rodar os executáveis diretamente no modo console (debug) para ver os logs em tempo real:

**Para rodar o Emulador de Licença:**
```cmd
license_service.exe --console
```

**Para rodar o Proxy de Captura:**
```cmd
license_proxy_service.exe --console
```

## Como Instalar (Serviço do Windows)

Para instalar os serviços e mantê-los rodando em background:

```cmd
license_service.exe --install
```
*Isso criará o serviço "MuDevs License Service".*

Para desinstalar:
```cmd
license_service.exe --uninstall
```

## Estrutura de Logs

Por padrão, os executáveis gerarão logs na pasta `C:\logs`.
O proxy também salvará os pacotes binários interceptados em `C:\logs\captures` para análise posterior em editores hexadecimais ou ferramentas como Wireshark.

---
**Aviso:** Este projeto tem finalidade estritamente educacional para pesquisa de rede e engenharia reversa de protocolos TCP.
