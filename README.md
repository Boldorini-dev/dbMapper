# dbMapper

Aplicativo desktop (WPF, .NET 8, Windows) para visualizar o esquema de um banco de dados como um mapa interativo, com relacionamentos de chave estrangeira apontando para as colunas exatas, e para exportar o banco em SQL.

## Bancos suportados

- PostgreSQL (`Npgsql`)
- MySQL / MariaDB (`MySqlConnector`)
- SQL Server (`Microsoft.Data.SqlClient`)
- SQLite (`Microsoft.Data.Sqlite`, pelo arquivo `.db`, `.sqlite` ou `.sqlite3`)

## Funcionalidades

### Mapa do esquema

- Cada tabela aparece como um card com suas colunas, marcadas como `[PK]`, `[FK]` ou `[PK/FK]`, com o tipo de dado.
- As foreign keys são desenhadas como curvas que saem da coluna de origem e chegam na coluna referenciada, com seta.
- Ao passar o mouse sobre uma linha de relacionamento, ela é destacada e mostra o tooltip `tabela.coluna → tabela_referenciada.coluna`.
- Filtro de tabelas na lateral, com busca por nome de tabela ou coluna, e seleção de quais tabelas aparecem no mapa.
- Navegação: arrastar o fundo ou usar botão direito, botão do meio ou `Espaço` + arrastar para mover; roda do mouse para zoom no ponto do cursor; botões de zoom, **Ajustar Tela** e **Reset**.
- Arrastar as tabelas para reposicioná-las. **Auto-Organizar** recalcula o layout.

### Exportação

- **UML (PlantUML):** código gerado, copiável, salvo em `uml/esquema.puml` ao lado do executável.
- **Draw.io (`.drawio`), JSON e GraphML** a partir do mapa atual.
- **Exportação SQL** (aba *Exportar SQL / Backup*), com estes modos:
  - **Estrutura + Dados:** `CREATE TABLE` (com PKs e FKs) e `INSERT`s.
  - **Apenas Estrutura:** somente o DDL.
  - **Somente Dados:** somente os `INSERT`s.
  - **Backup Completo:** inclui `DROP TABLE IF EXISTS`, transação (`BEGIN`/`COMMIT`) e cabeçalho com metadados.
- Saída em **arquivo único** ou **um arquivo por tabela**. É possível exportar apenas as tabelas selecionadas no mapa.
- Para PostgreSQL, há a opção de usar o `pg_dump.exe` (com caminho configurável). Nesse caso, o modo Backup gera um `.backup` binário.

## Requisitos

- Windows 10/11
- .NET 8 SDK (para compilar) ou runtime .NET 8 Desktop (para executar)
- Acesso de rede ao banco de dados que você quer mapear

## Configuração da conexão

As credenciais ficam no `appsettings.json`, que **não vai para o repositório** (está no `.gitignore`). Para começar:

1. Copie `appsettings.example.json` para `appsettings.json`.
2. Ajuste `DatabaseProvider` (`PostgreSql`, `MySql`, `SqlServer` ou `Sqlite`) e a string de conexão do provedor escolhido.
3. Coloque o `appsettings.json` ao lado do executável (ou na pasta de onde você o inicia).

Também é possível configurar tudo pela tela **⚙ Conexão** do próprio app, que grava o arquivo para você e tem o botão **Testar Conexão**.

As configurações de exportação (pasta de destino, formato, caminho do `pg_dump`) são salvas em `%LOCALAPPDATA%\dbMapper\exportSettings.json`. Essas configurações não contêm senha.

## Como compilar e executar

```powershell
git clone https://github.com/Boldorini-dev/dbMapper.git
cd dbMapper\src\dbMapper.Desktop

# compilar
dotnet build -c Release

# executar
dotnet run -c Release
```

Para gerar uma pasta pronta para distribuir:

```powershell
dotnet publish -c Release -o ..\..\publish
```

## Segurança

- Nunca publique o `appsettings.json` real. Ele contém usuário e senha do banco.
- Os arquivos `.sql` exportados podem conter todos os dados da base. Trate-os como dados sensíveis.
- Use um usuário do banco com permissão somente de leitura para o mapeamento e a exportação.

## Estrutura do projeto

```
src/dbMapper.Desktop/
├── dbMapper.Data/        # Modelos (TableInfo, ColumnInfo, ForeignKeyInfo),
│                         # DatabaseProvider, DatabaseConfig e DbSchemaReader
├── dbMapper.Services/    # SqlExporter, PlantUmlGenerator, UmlExporter, SchemaDiagramRenderer
└── UI/                   # MainWindow, SettingsWindow e App (XAML + code-behind)
```

## Licença

Defina a licença antes de aceitar contribuições. Sem uma licença explícita, o código fica protegido por direitos autorais padrão.
