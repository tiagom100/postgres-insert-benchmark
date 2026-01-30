# ============================================================================
# PostgreSQL Movement Database - Setup Script
# ============================================================================
# Description: Complete environment setup script for PostgreSQL Movement DB
#              1. Clean previous environment
#              2. Validate cleanup
#              3. Start PostgreSQL
#              4. Apply migrations with Flyway
#              5. Validate setup
# Usage: .\setup.ps1
# ============================================================================

param(
    [switch]$SkipValidation,
    [switch]$Verbose
)

# Cores para output
function Write-Success { Write-Host "✓ $args" -ForegroundColor Green }
function Write-Error { Write-Host "✗ $args" -ForegroundColor Red }
function Write-Warning { Write-Host "⚠ $args" -ForegroundColor Yellow }
function Write-Info { Write-Host "ℹ $args" -ForegroundColor Cyan }
function Write-Step { Write-Host "`n▶ $args" -ForegroundColor Blue }

function Write-Header {
    Write-Host ""
    Write-Host "╔════════════════════════════════════════════════════════════════╗" -ForegroundColor Blue
    Write-Host "║     PostgreSQL Movement Database - Complete Setup            ║" -ForegroundColor Blue
    Write-Host "╚════════════════════════════════════════════════════════════════╝" -ForegroundColor Blue
    Write-Host ""
}

# ============================================================================
# Funções Auxiliares
# ============================================================================

function Test-ContainerExists {
    param([string]$ContainerName)
    $exists = docker ps -a --filter "name=$ContainerName" --format "{{.Names}}" 2>$null
    return [bool]$exists
}

function Test-ContainerRunning {
    param([string]$ContainerName)
    $running = docker ps --filter "name=$ContainerName" --format "{{.Names}}" 2>$null
    return [bool]$running
}

function Wait-ForPostgres {
    param(
        [int]$MaxAttempts = 30,
        [int]$DelaySeconds = 2
    )
    
    Write-Info "Aguardando PostgreSQL ficar pronto..."
    
    for ($i = 1; $i -le $MaxAttempts; $i++) {
        $healthcheck = docker-compose exec -T postgres pg_isready -U postgres 2>$null
        if ($LASTEXITCODE -eq 0) {
            Write-Success "PostgreSQL está pronto! (tentativa $i/$MaxAttempts)"
            return $true
        }
        
        if ($Verbose) {
            Write-Host "  Tentativa $i/$MaxAttempts..." -ForegroundColor Gray
        }
        Start-Sleep -Seconds $DelaySeconds
    }
    
    Write-Error "PostgreSQL não ficou pronto após $MaxAttempts tentativas"
    return $false
}

# ============================================================================
# Etapas do Setup
# ============================================================================

function Step1-CleanEnvironment {
    Write-Step "ETAPA 1: Limpando ambiente anterior"
    
    Write-Info "Parando containers via docker-compose..."
    docker-compose down -v 2>$null
    
    if ($LASTEXITCODE -eq 0) {
        Write-Success "Docker Compose down executado"
    }
    
    # Remover containers específicos que possam ter ficado
    $containers = @("movement_db_postgres", "movement_db_flyway", "movement_db_pgadmin")
    $removed = 0
    
    foreach ($container in $containers) {
        if (Test-ContainerExists $container) {
            Write-Info "Removendo container: $container"
            docker rm -f $container 2>$null | Out-Null
            if ($LASTEXITCODE -eq 0) {
                $removed++
            }
        }
    }
    
    if ($removed -gt 0) {
        Write-Success "Removidos $removed container(s) órfão(s)"
    } else {
        Write-Success "Nenhum container órfão encontrado"
    }
}

function Step2-ValidateCleanup {
    Write-Step "ETAPA 2: Validando limpeza"
    
    $containers = @("movement_db_postgres", "movement_db_flyway", "movement_db_pgadmin")
    $stillExists = @()
    
    foreach ($container in $containers) {
        if (Test-ContainerExists $container) {
            $stillExists += $container
        }
    }
    
    if ($stillExists.Count -eq 0) {
        Write-Success "Todos os containers foram removidos"
        return $true
    } else {
        Write-Error "Alguns containers ainda existem: $($stillExists -join ', ')"
        return $false
    }
}

function Step3-StartPostgreSQL {
    Write-Step "ETAPA 3: Iniciando PostgreSQL"
    
    Write-Info "Subindo container PostgreSQL..."
    docker-compose up -d postgres
    
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Falha ao iniciar PostgreSQL"
        return $false
    }
    
    Write-Success "Container PostgreSQL iniciado"
    
    # Aguardar PostgreSQL ficar pronto
    $ready = Wait-ForPostgres
    
    if (-not $ready) {
        Write-Error "PostgreSQL não ficou pronto a tempo"
        return $false
    }
    
    return $true
}

function Step4-ApplyMigrations {
    Write-Step "ETAPA 4: Aplicando migrations com Flyway"
    
    Write-Info "Executando Flyway migrations..."
    docker-compose up flyway
    
    $flywayExitCode = $LASTEXITCODE
    
    # Verificar se container Flyway executou com sucesso
    if ($flywayExitCode -ne 0) {
        Write-Error "Flyway falhou com código de saída: $flywayExitCode"
        Write-Warning "Verifique os logs acima para detalhes do erro"
        return $false
    }
    
    # Aguardar um pouco para garantir que tudo foi aplicado
    Start-Sleep -Seconds 2
    
    Write-Success "Migrations aplicadas com sucesso"
    return $true
}

function Step5-ValidateSetup {
    Write-Step "ETAPA 5: Validando instalação"
    
    if ($SkipValidation) {
        Write-Warning "Validação pulada (parâmetro -SkipValidation)"
        return $true
    }
    
    # Verificar se PostgreSQL está rodando
    if (-not (Test-ContainerRunning "movement_db_postgres")) {
        Write-Error "Container PostgreSQL não está rodando"
        return $false
    }
    Write-Success "Container PostgreSQL está rodando"
    
    # Verificar conexão com banco
    Write-Info "Testando conexão com banco de dados..."
    
    # Tentar conectar algumas vezes (pode demorar um pouco após migrations)
    $maxAttempts = 5
    $connected = $false
    
    for ($i = 1; $i -le $maxAttempts; $i++) {
        $testQuery = docker-compose exec -T postgres psql -U postgres -d movement_db -t -c "SELECT 1;" 2>$null
        
        if ($LASTEXITCODE -eq 0) {
            $connected = $true
            break
        }
        
        if ($i -lt $maxAttempts) {
            if ($Verbose) {
                Write-Host "  Tentativa $i/$maxAttempts falhou, tentando novamente..." -ForegroundColor Gray
            }
            Start-Sleep -Seconds 2
        }
    }
    
    if (-not $connected) {
        Write-Error "Não foi possível conectar ao banco de dados após $maxAttempts tentativas"
        return $false
    }
    Write-Success "Conexão com banco de dados OK"
    
    # Verificar se migrations foram aplicadas
    Write-Info "Verificando migrations aplicadas..."
    $migrationsQuery = docker-compose exec -T postgres psql -U postgres -d movement_db -t -c "SELECT COUNT(*) FROM flyway_schema_history WHERE success = true;" 2>$null
    
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "Não foi possível verificar histórico do Flyway"
    } else {
        $count = $migrationsQuery.Trim()
        if ($count) {
            Write-Success "Migrations bem-sucedidas: $count"
        }
    }
    
    return $true
}

function Show-Summary {
    Write-Host ""
    Write-Host "╔════════════════════════════════════════════════════════════════╗" -ForegroundColor Green
    Write-Host "║                    SETUP CONCLUÍDO COM SUCESSO                ║" -ForegroundColor Green
    Write-Host "╚════════════════════════════════════════════════════════════════╝" -ForegroundColor Green
    Write-Host ""
    Write-Host "📊 Status dos Serviços:" -ForegroundColor Cyan
    docker-compose ps
    Write-Host ""
    Write-Host "📝 Próximos Passos:" -ForegroundColor Yellow
    Write-Host "  • Conectar ao banco:"
    Write-Host "    docker-compose exec postgres psql -U postgres -d movement_db"
    Write-Host ""
    Write-Host "  • Ver logs:"
    Write-Host "    docker-compose logs -f postgres"
    Write-Host ""
    Write-Host "  • Gerenciar via script:"
    Write-Host "    .\flyway.ps1 help"
    Write-Host ""
    Write-Host "  • Interface gráfica (PgAdmin):"
    Write-Host "    .\flyway.ps1 pgadmin"
    Write-Host "    ou"
    Write-Host "    .\setup-pgadmin.ps1"
    Write-Host ""
}

# ============================================================================
# Funções de Configuração
# ============================================================================

function Setup-LocalEnvironment {
    # Verificar se .env.local existe e copiar para .env temporariamente
    if (Test-Path ".env.local") {
        Write-Info "Usando configuração local (.env.local)..."
        
        # Fazer backup do .env original se existir
        if (Test-Path ".env") {
            Copy-Item ".env" ".env.backup" -Force
            Write-Info "Backup do .env criado (.env.backup)"
        }
        
        # Copiar .env.local para .env
        Copy-Item ".env.local" ".env" -Force
        Write-Success "Configuração local ativada"
        return $true
    }
    elseif (Test-Path ".env") {
        Write-Warning ".env encontrado mas .env.local não existe"
        Write-Warning "Usando .env existente (pode ser configuração remota)"
        return $true
    }
    else {
        Write-Error "Nenhum arquivo de configuração encontrado"
        Write-Info "Crie .env.local ou .env antes de continuar"
        return $false
    }
}

function Restore-Environment {
    # Restaurar .env original se havia backup
    if (Test-Path ".env.backup") {
        Move-Item ".env.backup" ".env" -Force
        Write-Info "Configuração original restaurada"
    }
}

# ============================================================================
# Execução Principal
# ============================================================================

Write-Header

$ErrorActionPreference = "Continue"
$success = $true

try {
    # Setup: Configurar ambiente local
    if (-not (Setup-LocalEnvironment)) {
        exit 1
    }
    
    # Etapa 1: Limpar ambiente
    Step1-CleanEnvironment
    
    # Etapa 2: Validar limpeza
    if (-not (Step2-ValidateCleanup)) {
        Write-Warning "Limpeza não completamente validada, mas continuando..."
    }
    
    # Etapa 3: Iniciar PostgreSQL
    if (-not (Step3-StartPostgreSQL)) {
        Write-Error "Falha ao iniciar PostgreSQL"
        $success = $false
        exit 1
    }
    
    # Etapa 4: Aplicar migrations
    if (-not (Step4-ApplyMigrations)) {
        Write-Error "Falha ao aplicar migrations"
        Write-Host ""
        Write-Host "💡 Dica: Verifique se há migrations duplicadas ou com erros" -ForegroundColor Yellow
        Write-Host "   Execute: .\validate-migrations.ps1" -ForegroundColor Yellow
        $success = $false
        exit 1
    }
    
    # Etapa 5: Validar setup
    if (-not (Step5-ValidateSetup)) {
        Write-Warning "Validação encontrou problemas"
        $success = $false
    }
    
    # Mostrar resumo se tudo correu bem
    if ($success) {
        Show-Summary
    } else {
        Write-Error "`nSetup completado com avisos. Verifique os logs acima."
    }
    
} catch {
    Write-Error "Erro durante execução: $_"
    Write-Error $_.ScriptStackTrace
    exit 1
} finally {
    # Restaurar ambiente original
    Restore-Environment
}

# Exit code
if ($success) {
    exit 0
} else {
    exit 1
}
