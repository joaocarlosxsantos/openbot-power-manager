# OpenBot Power Manager

Repositório: `openbot-power-manager` (<https://github.com/joaocarlosxsantos/openbot-power-manager>)

Utilitário para Windows que acorda o PC antes de automações agendadas e impede que ele durma enquanto elas estão rodando.

Funciona com dois agendadores:

- **OpenBot** (ciclo atual): um monitor lê o banco do OpenBot em modo somente leitura, segura o PC acordado enquanto há trabalho e programa os próximos despertares.
- **Orca** (ciclo legado): consulta as automações pelo CLI do Orca e agenda o próximo despertar no Agendador de Tarefas.

A hibernação por inatividade continua por conta das opções de energia do próprio Windows.

## Requisitos

- Windows 11
- .NET 8 SDK
- Temporizadores de ativação permitidos no plano de energia (`Opções de Energia > Suspensão > Permitir temporizadores de ativação`). Acordar da hibernação também depende do hardware e do firmware.
- OpenBot (banco em `%APPDATA%\OpenBot\openbot.db`) ou o app Orca instalado em `%LOCALAPPDATA%\Programs\orca`

## Compilar e testar

```powershell
dotnet build -c Release
dotnet test
powershell -ExecutionPolicy Bypass -File .\scripts\tests\Test-OpenBotPowerManagerScripts.ps1
```

O executável de build sai em `src\OrcaPowerManager\bin\Release\net8.0-windows\OrcaPowerManager.exe`. Ele não abre janela; acompanhe o resultado pelos logs.

## Experimentar sem mudar nada no Windows

```powershell
.\src\OrcaPowerManager\bin\Release\net8.0-windows\OrcaPowerManager.exe --dry-run
```

`--dry-run` só lê o estado do OpenBot e registra no log. Use `--db <caminho>` para apontar outro banco.

## Instalar o ciclo OpenBot

Publique o executável em `%LOCALAPPDATA%\Programs\OpenBotPowerManager` e registre as tarefas apontando para ele:

```powershell
dotnet publish .\src\OrcaPowerManager\OrcaPowerManager.csproj -c Release -o "$env:LOCALAPPDATA\Programs\OpenBotPowerManager"
powershell -ExecutionPolicy Bypass -File .\scripts\Install-OpenBotPowerManager.ps1 -Executable "$env:LOCALAPPDATA\Programs\OpenBotPowerManager\OrcaPowerManager.exe"
```

O instalador cria duas tarefas no Agendador de Tarefas, com o usuário logado e sem privilégio de administrador (`LeastPrivilege`):

| Tarefa | Quando roda | O que faz |
| --- | --- | --- |
| `OpenBotPowerManagerStartup` | no logon | inicia o monitor (`--monitor`) |
| `OpenBotPowerManagerWake` | nos horários agendados, podendo acordar o PC | aciona o monitor (`--wake`) |

O backup para reversão fica em `%LOCALAPPDATA%\OrcaPowerManager\task-backup`. Se o registro de alguma tarefa falhar, o instalador desfaz as alterações.

Para remover:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Uninstall-OpenBotPowerManager.ps1
```

As tarefas apontam para o executável instalado em `%LOCALAPPDATA%\Programs\OpenBotPowerManager\OrcaPowerManager.exe`. Se você mover ou apagar essa pasta, desinstale antes.

## Modos de linha de comando

| Argumento | Efeito |
| --- | --- |
| `--dry-run [--db caminho]` | lê o estado do OpenBot e registra no log (padrão sem argumentos) |
| `--monitor [--lead-minutes 1..60]` | monitor do OpenBot; antecedência padrão de 5 minutos |
| `--wake` | inicia a tarefa do monitor |
| `--plan [--lead-minutes 1..60]` | Orca: agenda o próximo despertar; antecedência padrão de 3 minutos |
| `--wake-check` | Orca: verificação após acordar, por no máximo 2 horas |

## Comportamento em caso de erro

Se o banco do OpenBot não puder ser lido ou tiver um estado desconhecido, o monitor considera que há trabalho em andamento e **mantém o PC acordado**. Se o PC não dormir, confira o log.

## Logs

- OpenBot: `%LOCALAPPDATA%\OrcaPowerManager\openbot-power.log`
- Orca: `%USERPROFILE%\.orca\logs\power-manager.log`

## Licença

[MIT](LICENSE)
