# ============================================
# Script para configurar e subir PgAdmin
# Interface Gráfica para PostgreSQL
# ============================================

Write-Host "🚀 Iniciando PgAdmin..." -ForegroundColor Green

# Verificar se o PostgreSQL está rodando
Write-Host "`n🔍 Verificando se PostgreSQL está rodando..." -ForegroundColor Cyan
$postgresStatus = docker ps --filter "name=movement_db_postgres" --filter "status=running" --quiet

if (-not $postgresStatus) {
    Write-Host "⚠️  PostgreSQL não está rodando!" -ForegroundColor Yellow
    Write-Host "   Iniciando PostgreSQL primeiro..." -ForegroundColor Yellow
    docker-compose up -d postgres
    
    Write-Host "`n⏳ Aguardando PostgreSQL inicializar (10 segundos)..." -ForegroundColor Yellow
    Start-Sleep -Seconds 10
}
else {
    Write-Host "✓ PostgreSQL já está rodando" -ForegroundColor Green
}

# Subir PgAdmin usando o profile tools
Write-Host "`n🌐 Iniciando PgAdmin..." -ForegroundColor Cyan
docker-compose --profile tools up -d pgadmin

# Aguardar PgAdmin inicializar
Write-Host "`n⏳ Aguardando PgAdmin inicializar (5 segundos)..." -ForegroundColor Yellow
Start-Sleep -Seconds 5

# Verificar status
Write-Host "`n📊 Status dos serviços:" -ForegroundColor Cyan
docker-compose ps

# Carregar variáveis de ambiente
$envFile = ".env"
if (-not (Test-Path $envFile)) {
    $envFile = ".env.example"
}

$pgadminEmail = "admin@movement.local"
$pgadminPassword = "admin"
$pgadminPort = "5050"

if (Test-Path $envFile) {
    Get-Content $envFile | ForEach-Object {
        if ($_ -match '^PGADMIN_EMAIL=(.*)$') {
            $pgadminEmail = $matches[1]
        }
        elseif ($_ -match '^PGADMIN_PASSWORD=(.*)$') {
            $pgadminPassword = $matches[1]
        }
        elseif ($_ -match '^PGADMIN_PORT=(.*)$') {
            $pgadminPort = $matches[1]
        }
    }
}

# Mostrar informações de acesso
Write-Host "`n✅ PgAdmin iniciado com sucesso!" -ForegroundColor Green
Write-Host "`n╔════════════════════════════════════════════════════════════╗" -ForegroundColor Blue
Write-Host "║                  INFORMAÇÕES DE ACESSO                     ║" -ForegroundColor Blue
Write-Host "╚════════════════════════════════════════════════════════════╝" -ForegroundColor Blue
Write-Host "`n  🌐 URL:      http://localhost:$pgadminPort" -ForegroundColor Cyan
Write-Host "  📧 Email:    $pgadminEmail" -ForegroundColor Cyan
Write-Host "  🔑 Senha:    $pgadminPassword" -ForegroundColor Cyan
Write-Host ""

# Instruções para conectar ao PostgreSQL
Write-Host "`n╔════════════════════════════════════════════════════════════╗" -ForegroundColor Yellow
Write-Host "║            COMO CONECTAR AO POSTGRESQL NO PGADMIN         ║" -ForegroundColor Yellow
Write-Host "╚════════════════════════════════════════════════════════════╝" -ForegroundColor Yellow
Write-Host ""
Write-Host "  1. Acesse http://localhost:$pgadminPort no navegador" -ForegroundColor White
Write-Host "  2. Faça login com as credenciais acima" -ForegroundColor White
Write-Host "  3. Clique em 'Add New Server'" -ForegroundColor White
Write-Host "  4. Na aba 'General':" -ForegroundColor White
Write-Host "     - Name: Movement Database" -ForegroundColor Gray
Write-Host "  5. Na aba 'Connection':" -ForegroundColor White
Write-Host "     - Host: postgres" -ForegroundColor Gray
Write-Host "     - Port: 5432" -ForegroundColor Gray
Write-Host "     - Maintenance database: movement_db" -ForegroundColor Gray
Write-Host "     - Username: postgres" -ForegroundColor Gray
Write-Host "     - Password: [sua senha do .env]" -ForegroundColor Gray
Write-Host "  6. Clique em 'Save'" -ForegroundColor White
Write-Host ""

Write-Host "💡 Dica: Use 'postgres' como hostname, não 'localhost'!" -ForegroundColor Yellow
Write-Host "   (O PgAdmin está dentro da rede Docker)" -ForegroundColor Yellow
Write-Host ""

# Abrir navegador automaticamente
Write-Host "🌐 Abrindo navegador..." -ForegroundColor Cyan
Start-Process "http://localhost:$pgadminPort"

Write-Host "`n🎉 Setup do PgAdmin concluído!" -ForegroundColor Green
Write-Host "`nPara parar o PgAdmin: docker-compose stop pgadmin" -ForegroundColor Yellow
Write-Host "Para ver logs: docker-compose logs -f pgadmin" -ForegroundColor Yellow
Write-Host ""
