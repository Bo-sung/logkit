# LogKit 운영 계약 회귀 테스트. Windows PowerShell 5.1 의 Pester 3.4 및 Pester 5 양쪽에서 모두 동작한다.
#
#   Invoke-Pester .\tools\tests\OpsContract.Tests.ps1 -PassThru
#
# 규칙:
# - 모든 파일 작업은 TestDrive:(%TEMP% 아래 GUID 폴더) 안에서만 하고 Describe 종료 시 자동 정리한다.
# - 실제 레지스트리·방화벽·서비스·운영 경로(수신 서버 폴더 등)는 절대 건드리지 않는다.
# - 프로세스 종료 계약 검증은 테스트가 직접 띄운 임시 프로세스(Sleep/청취자)에만 적용하고 AfterAll에서 정리한다.
# - 운영에서 쓰는 키·주소·프로젝트 별명은 넣지 않고 contract- 접두사 더미만 쓴다.

Import-Module (Join-Path $PSScriptRoot 'OpsContract.Helpers.psm1') -Force -Global

# -----------------------------------------------------------------------------------------------
# 1. LogKitOps.psm1 설정·락·원자 쓰기·ACL 계약
# -----------------------------------------------------------------------------------------------

Describe 'LogKitOps module contracts' {

    BeforeAll {
        if (-not (Get-Command Get-OpsContractEnv -ErrorAction SilentlyContinue)) {
            Import-Module (Join-Path $PSScriptRoot 'OpsContract.Helpers.psm1') -Force -Global
        }
        $script:Env = Get-OpsContractEnv
        Import-Module $script:Env.OpsModulePath -Force -Global
    }

    Context 'Get-LogKitOpsConfig precedence (Overrides > local JSON > defaults)' {

        It 'clean environment yields documented defaults without site-specific values' {
            # 기본값 검증은 복사 모듈을 자식 프로세스로 가져와 tools\ops.local.json 의 영향을 받지 않게 한다.
            $copyDir = Join-Path (New-IsolatedRoot -Prefix 'modclean') 'module'
            New-Item -ItemType Directory -Path $copyDir -Force | Out-Null
            Copy-Item -LiteralPath $script:Env.OpsModulePath -Destination $copyDir

            $command = 'Import-Module ''' + (Join-Path $copyDir 'LogKitOps.psm1') + ''' -Force -Global; (Get-LogKitOpsConfig | ConvertTo-Json -Compress)'
            $raw = & powershell.exe -NoProfile -ExecutionPolicy Bypass -Command $command
            Assert-Equal ($LASTEXITCODE -eq 0) $true

            $cfg = (($raw -join '') | ConvertFrom-Json)
            Assert-Equal $cfg.IngestPort 5000
            foreach ($field in @('IngestDir', 'IngestHost', 'IngestTask', 'SecretsDir', 'Template', 'ReposRoot', 'DeployRoot', 'RegistryPath')) {
                Assert-Equal ([string]$cfg.$field) ''
            }
            Assert-Equal ([System.IO.Path]::GetFileName([string]$cfg.StopHook)) 'Stop-LogKitConsole.ps1'
        }

        It 'local JSON file overrides the built-in defaults' {
            $opsPath = Join-Path (New-IsolatedRoot -Prefix 'opsjson') 'ops.local.json'
            Write-JsonFile -Path $opsPath -Content ([ordered]@{ IngestPort = 6001; ReposRoot = 'R:\file-side' })

            $cfg = Get-LogKitOpsConfig -Path $opsPath
            Assert-Equal $cfg.IngestPort 6001
            Assert-Equal $cfg.ReposRoot 'R:\file-side'
            Assert-Equal $cfg.IngestHost ''
        }

        It 'explicit Overrides win over the local JSON and the defaults' {
            $opsPath = Join-Path (New-IsolatedRoot -Prefix 'opsover') 'ops.local.json'
            Write-JsonFile -Path $opsPath -Content ([ordered]@{ IngestPort = 6001; IngestDir = 'R:\from-file' })

            $overrides = @{ IngestPort = 7001; IngestDir = 'R:\from-override' }
            $cfg = Get-LogKitOpsConfig -Path $opsPath -Overrides $overrides
            Assert-Equal $cfg.IngestPort 7001
            Assert-Equal $cfg.IngestDir 'R:\from-override'
            Assert-Equal $cfg.ReposRoot ''
        }

        It 'rejects an explicitly specified config file that does not exist' {
            $missing = Join-Path (New-IsolatedRoot -Prefix 'opsmissing') 'nope.json'
            Assert-Throws { Get-LogKitOpsConfig -Path $missing }
        }

        It 'Assert-LogKitRequiredConfig names every missing field' {
            $opsPath = Join-Path (New-IsolatedRoot -Prefix 'opsreq') 'ops.local.json'
            Write-JsonFile -Path $opsPath -Content ([ordered]@{ IngestPort = 6001 })
            $cfg = Get-LogKitOpsConfig -Path $opsPath

            Assert-Throws { Assert-LogKitRequiredConfig -Config $cfg -Fields @('IngestDir', 'IngestPort', 'SecretsDir') }
            Assert-NoThrow { Assert-LogKitRequiredConfig -Config (Get-LogKitOpsConfig -Path $opsPath -Overrides @{ IngestDir = 'R:\ok'; SecretsDir = 'R:\sec'; IngestHost = 'h.invalid' }) -Fields @('IngestDir', 'IngestPort', 'IngestHost', 'SecretsDir') }
        }
    }

    Context 'Write-LogKitAtomicText' {

        It 'writes UTF-8 without BOM and leaves no .tmp residue' {
            $root = New-IsolatedRoot -Prefix 'atomic'
            $target = Join-Path $root 'payload.txt'
            $text = "hello logkit`r`n한글 line é`r`n"

            Write-LogKitAtomicText -Path $target -Text $text

            Assert-Equal (Get-TextFile -Path $target) $text
            $bytes = [System.IO.File]::ReadAllBytes($target)
            Assert-Equal ($bytes.Length -ge 1) $true
            Assert-Equal ($bytes[0] -ne [byte]0xEF) $true
            $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq [byte]0xEF -and $bytes[1] -eq [byte]0xBB -and $bytes[2] -eq [byte]0xBF)
            Assert-Equal $hasBom $false
            Assert-Equal @(Get-ChildItem -LiteralPath $root -Filter '*.tmp' -File).Count 0

            Write-LogKitAtomicText -Path $target -Text 'replaced'
            Assert-Equal (Get-TextFile -Path $target) 'replaced'
            Assert-Equal @(Get-ChildItem -LiteralPath $root -Filter '*.tmp' -File).Count 0
        }
    }

    Context 'Protect-LogKitSecretPath' {

        It 'blocks inheritance and keeps only the current user, SYSTEM and Administrators' {
            $root = New-IsolatedRoot -Prefix 'aclfile'
            $file = Join-Path $root 'secret.json'
            Write-JsonFile -Path $file -Content ([ordered]@{ token = 'contract-dummy-secret' })

            # Broad ACE(Everyone 읽기)를 먼저 심어두면 Protect 후 제거되는지 확인한다.
            $everyone = New-Object System.Security.Principal.SecurityIdentifier(
                [System.Security.Principal.WellKnownSidType]::WorldSid, $null)
            $acl = [System.IO.File]::GetAccessControl($file)
            $rule = New-Object System.Security.AccessControl.FileSystemAccessRule(
                $everyone,
                [System.Security.AccessControl.FileSystemRights]::ReadAndExecute,
                [System.Security.AccessControl.InheritanceFlags]::None,
                [System.Security.AccessControl.PropagationFlags]::None,
                [System.Security.AccessControl.AccessControlType]::Allow)
            $acl.AddAccessRule($rule)
            [System.IO.File]::SetAccessControl($file, $acl)

            Protect-LogKitSecretPath -Path $file

            $verify = [System.IO.File]::GetAccessControl($file, [System.Security.AccessControl.AccessControlSections]::Access)
            Assert-Equal $verify.AreAccessRulesProtected $true

            $current = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
            $systemSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
            $adminsSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
            $allowed = @($current.Value, $systemSid.Value, $adminsSid.Value)

            $rules = @($verify.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]))
            Assert-Equal ($rules.Count -gt 0) $true
            $currentUserHasFull = $false
            foreach ($entry in $rules) {
                Assert-Equal $entry.IsInherited $false
                Assert-Equal ($allowed -contains $entry.IdentityReference.Value) $true
                Assert-Equal ($entry.AccessControlType -eq [System.Security.AccessControl.AccessControlType]::Allow) $true
                if ($entry.IdentityReference.Value -eq $current.Value) {
                    if (($entry.FileSystemRights -band [System.Security.AccessControl.FileSystemRights]::FullControl) -eq [System.Security.AccessControl.FileSystemRights]::FullControl) {
                        $currentUserHasFull = $true
                    }
                }
            }
            Assert-Equal $currentUserHasFull $true
            Assert-Equal ($allowed -notcontains $everyone.Value) $true
            Assert-Equal @($rules | Where-Object { $_.IdentityReference.Value -eq $everyone.Value }).Count 0

            # 접근성 유지: 보호 뒤에도 소유자는 내용을 읽을 수 있어야 한다.
            Assert-Match (Get-TextFile -Path $file) 'contract-dummy-secret'
        }

        It 'protects a secrets directory with inheritance blocking' {
            $root = New-IsolatedRoot -Prefix 'acldir'
            $dir = Join-Path $root 'secrets'
            New-Item -ItemType Directory -Path $dir | Out-Null

            Protect-LogKitSecretPath -Path $dir

            $verify = [System.IO.Directory]::GetAccessControl($dir, [System.Security.AccessControl.AccessControlSections]::Access)
            Assert-Equal $verify.AreAccessRulesProtected $true
            Assert-Equal @($verify.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]) |
                Where-Object { $_.IsInherited }).Count 0
        }

        It 'refuses a path that does not exist' {
            $missing = Join-Path (New-IsolatedRoot -Prefix 'aclmissing') 'ghost.txt'
            Assert-Throws { Protect-LogKitSecretPath -Path $missing }
        }
    }

    Context 'Enter-LogKitOpsLock' {

        It 'grants an exclusive lock, blocks a second holder, and is re-acquirable after Dispose' {
            $root = New-IsolatedRoot -Prefix 'lock'
            $lockFile = Join-Path $root '.logkit-ops.lock'

            $handle = Enter-LogKitOpsLock -IngestDir $root -TimeoutSeconds 2
            Assert-NotNullOrEmpty $handle
            Assert-Equal (Test-Path -LiteralPath $lockFile -PathType Leaf) $true

            Assert-Throws { Enter-LogKitOpsLock -IngestDir $root -TimeoutSeconds 0 }

            $handle.Dispose()
            Assert-Equal (Test-Path -LiteralPath $lockFile -PathType Leaf) $false

            $again = Enter-LogKitOpsLock -IngestDir $root -TimeoutSeconds 2
            Assert-NotNullOrEmpty $again
            $again.Dispose()
            Assert-Equal (Test-Path -LiteralPath $lockFile -PathType Leaf) $false
        }

        It 'refuses to lock a directory that does not exist' {
            $missing = Join-Path (New-IsolatedRoot -Prefix 'lockmissing') 'no-such-dir'
            Assert-Throws { Enter-LogKitOpsLock -IngestDir $missing -TimeoutSeconds 0 }
        }
    }
}

# -----------------------------------------------------------------------------------------------
# 2. project-keys.ps1 드라이런 & 충돌 검증
# -----------------------------------------------------------------------------------------------

Describe 'project-keys.ps1 dry-run and conflict contracts' {

    BeforeAll {
        if (-not (Get-Command Get-OpsContractEnv -ErrorAction SilentlyContinue)) {
            Import-Module (Join-Path $PSScriptRoot 'OpsContract.Helpers.psm1') -Force -Global
        }
        $script:Env = Get-OpsContractEnv
        Import-Module $script:Env.OpsModulePath -Force -Global

        $script:pkRoot = New-IsolatedRoot -Prefix 'pk'
        $script:pkIngest = Join-Path $script:pkRoot 'ingest'
        $script:pkSecrets = Join-Path $script:pkRoot 'secrets'
        New-Item -ItemType Directory -Path $script:pkIngest | Out-Null
        New-Item -ItemType Directory -Path $script:pkSecrets | Out-Null

        $script:pkAppsettings = Join-Path $script:pkIngest 'appsettings.json'
        Write-JsonFile -Path $script:pkAppsettings -Content ([ordered]@{
            ApiKey          = 'contract-global-alpha'
            Projects        = [ordered]@{}
            ProjectReadKeys = [ordered]@{}
        })

        $script:pkOps = Join-Path $script:pkRoot 'ops.local.json'
        Write-JsonFile -Path $script:pkOps -Content ([ordered]@{
            IngestDir  = $script:pkIngest
            IngestPort = 5055
            IngestHost = 'logkit.example.invalid'
            SecretsDir = $script:pkSecrets
        })

        # 로그는 스냅샷 루트 밖에 둔다(스냅샷에 섞이지 않게).
        $script:pkLog = Join-Path (Resolve-Path -LiteralPath 'TestDrive:\').ProviderPath ('pk-log-' + [guid]::NewGuid().ToString('N') + '.txt')
    }

    It 'dry run prints the plan, touches nothing, and never prints keys' {
        $before = Get-TreeSnapshot -Root $script:pkRoot

        Invoke-ScriptLogged -ScriptPath $script:Env.ProjectKeysScript `
            -Parameters @{ Name = 'contract-probe'; OpsConfig = $script:pkOps } `
            -LogFile $script:pkLog

        Assert-NoTreeMutations -Root $script:pkRoot -Before $before
        Assert-NoSideChannelFiles -Root $script:pkRoot

        $log = Get-TextFile -Path $script:pkLog
        Assert-Equal ($log -match 'Dry run') $true
        Assert-Equal ($log -match 'contract-global-alpha') $false
        Assert-Equal (Test-Path -LiteralPath (Join-Path $script:pkSecrets 'contract-probe.txt')) $false
    }

    It 'refuses a read key identical to the upload key before writing anything' {
        Write-JsonFile -Path $script:pkAppsettings -Content ([ordered]@{
            ApiKey = 'contract-global-alpha'
            Projects = [ordered]@{ 'contract-probe' = 'contract-shared-key' }
            ProjectReadKeys = [ordered]@{ 'contract-probe' = 'contract-shared-key' }
        })
        $before = Get-TreeSnapshot -Root $script:pkRoot

        $thrown = ''
        try {
            Invoke-ScriptLogged -ScriptPath $script:Env.ProjectKeysScript `
                -Parameters @{ Name = 'contract-probe'; OpsConfig = $script:pkOps } `
                -LogFile $script:pkLog
        } catch {
            $thrown = $_.Exception.Message
        }
        Assert-Equal ($thrown.Length -gt 0) $true
        Assert-Equal ($thrown -match 'identical') $true

        Assert-NoTreeMutations -Root $script:pkRoot -Before $before
        Assert-NoSideChannelFiles -Root $script:pkRoot
    }

    It '-RotateRead dry run passes the conflict gate and still changes nothing' {
        $before = Get-TreeSnapshot -Root $script:pkRoot

        Invoke-ScriptLogged -ScriptPath $script:Env.ProjectKeysScript `
            -Parameters @{ Name = 'contract-probe'; OpsConfig = $script:pkOps; RotateRead = $true } `
            -LogFile $script:pkLog

        Assert-NoTreeMutations -Root $script:pkRoot -Before $before
        Assert-NoSideChannelFiles -Root $script:pkRoot

        $log = Get-TextFile -Path $script:pkLog
        Assert-Equal ($log -match '-RotateRead') $true
        Assert-Equal ($log -match 'Dry run') $true
        Assert-Equal ($log -match 'contract-shared-key') $false
    }
}

# -----------------------------------------------------------------------------------------------
# 3. new-project.ps1 드라이런 & -RefreshSecrets 드라이런 & 포트 갭 선택
# -----------------------------------------------------------------------------------------------

Describe 'new-project.ps1 dry-run contracts' {

    BeforeAll {
        if (-not (Get-Command Get-OpsContractEnv -ErrorAction SilentlyContinue)) {
            Import-Module (Join-Path $PSScriptRoot 'OpsContract.Helpers.psm1') -Force -Global
        }
        $script:Env = Get-OpsContractEnv
        Import-Module $script:Env.OpsModulePath -Force -Global

        $script:npRoot = New-IsolatedRoot -Prefix 'np'
        $script:npIngest = Join-Path $script:npRoot 'ingest'
        $script:npSecrets = Join-Path $script:npRoot 'secrets'
        $script:npRepos = Join-Path $script:npRoot 'repos'
        $script:npDeploy = Join-Path $script:npRoot 'deploy'
        New-Item -ItemType Directory -Path $script:npIngest | Out-Null
        New-Item -ItemType Directory -Path $script:npSecrets | Out-Null
        New-Item -ItemType Directory -Path $script:npRepos | Out-Null
        New-Item -ItemType Directory -Path $script:npDeploy | Out-Null

        $script:npAppsettings = Join-Path $script:npIngest 'appsettings.json'
        Write-JsonFile -Path $script:npAppsettings -Content ([ordered]@{
            ApiKey = 'contract-global-one'
            Projects = [ordered]@{
                'alpha-game' = 'contract-alpha-upload'
                'beta-game'  = 'contract-beta-upload'
            }
            ProjectReadKeys = [ordered]@{
                'alpha-game' = 'contract-alpha-read'
                'beta-game'  = 'contract-beta-read'
            }
        })

        # 등록부에 5001·5003만 채워져 있으면 다음 빈 포트는 5002(가장 작은 빈 포트)여야 한다.
        $script:npRegistry = Join-Path $script:npRoot 'analytics-registry.json'
        Write-JsonFile -Path $script:npRegistry -Content ([ordered]@{
            ingest = [ordered]@{ port = 5000; dir = $script:npIngest }
            projects = @(
                [ordered]@{ name = 'alpha-game'; port = 5001 },
                [ordered]@{ name = 'beta-game'; port = 5003 }
            )
        })

        $script:npOps = Join-Path $script:npRoot 'ops.local.json'
        Write-JsonFile -Path $script:npOps -Content ([ordered]@{
            Template     = (Join-Path $script:npRoot 'logkit-analytics-template')
            ReposRoot    = $script:npRepos
            DeployRoot   = $script:npDeploy
            IngestDir    = $script:npIngest
            IngestPort   = 5000
            IngestHost   = 'logkit.example.invalid'
            RegistryPath = $script:npRegistry
            SecretsDir   = $script:npSecrets
        })

        $script:npLog = Join-Path (Resolve-Path -LiteralPath 'TestDrive:\').ProviderPath ('np-log-' + [guid]::NewGuid().ToString('N') + '.txt')
    }

    It 'dry run picks the lowest free port (gap 5002) and mutates nothing' {
        if (Get-NetTCPConnection -LocalPort 5002 -State Listen -ErrorAction SilentlyContinue) {
            throw '환경 점검 실패: 이 머신의 TCP 5002 포트가 이미 청취 중이라 포트 갭 검증을 격리 실행할 수 없습니다.'
        }

        $before = Get-TreeSnapshot -Root $script:npRoot

        Invoke-ScriptLogged -ScriptPath $script:Env.NewProjectScript `
            -Parameters @{ Name = 'contract-probe'; OpsConfig = $script:npOps } `
            -LogFile $script:npLog

        Assert-NoTreeMutations -Root $script:npRoot -Before $before
        Assert-NoSideChannelFiles -Root $script:npRoot

        $log = Get-TextFile -Path $script:npLog
        Assert-Equal ($log -match 'Port\s*:\s*5002') $true
        Assert-Equal ($log -match 'Dry run') $true
        Assert-Equal ($log -match 'contract-alpha-upload') $false
        Assert-Equal @(Get-ChildItem -LiteralPath $script:npRepos -Force).Count 0
        Assert-Equal @(Get-ChildItem -LiteralPath $script:npDeploy -Force).Count 0
    }
}

Describe 'new-project.ps1 -RefreshSecrets dry-run contract' {

    BeforeAll {
        if (-not (Get-Command Get-OpsContractEnv -ErrorAction SilentlyContinue)) {
            Import-Module (Join-Path $PSScriptRoot 'OpsContract.Helpers.psm1') -Force -Global
        }
        $script:Env = Get-OpsContractEnv
        Import-Module $script:Env.OpsModulePath -Force -Global

        $script:rsRoot = New-IsolatedRoot -Prefix 'rs'
        $script:rsIngest = Join-Path $script:rsRoot 'ingest'
        $script:rsSecrets = Join-Path $script:rsRoot 'secrets'
        $script:rsDeployRoot = Join-Path $script:rsRoot 'deploy'
        $script:rsDeploy = Join-Path $script:rsDeployRoot 'contract-probe'
        New-Item -ItemType Directory -Path $script:rsIngest | Out-Null
        New-Item -ItemType Directory -Path $script:rsSecrets | Out-Null
        New-Item -ItemType Directory -Path $script:rsDeploy | Out-Null

        Write-JsonFile -Path (Join-Path $script:rsIngest 'appsettings.json') -Content ([ordered]@{
            ApiKey          = 'contract-probe-global'
            Projects        = [ordered]@{ 'contract-probe' = 'contract-probe-upload' }
            ProjectReadKeys = [ordered]@{ 'contract-probe' = 'contract-probe-read' }
        })

        Write-JsonFile -Path (Join-Path $script:rsDeploy 'appsettings.json') -Content ([ordered]@{
            ApiKey = 'contract-probe-analytics'
            Project = 'contract-probe'
        })

        Write-JsonFile -Path (Join-Path $script:rsRoot 'analytics-registry.json') -Content ([ordered]@{
            ingest = [ordered]@{ port = 5000; dir = $script:rsIngest }
            projects = @([ordered]@{
                name   = 'contract-probe'
                port   = 5007
                repo   = (Join-Path $script:rsRoot 'repos\logkit-analytics-contract-probe')
                deploy = $script:rsDeploy
            })
        })

        $secretsText = @(
            '# contract-probe analytics - addresses and keys (do not share, do not commit)',
            '',
            '## Keys (value on the line after the label; the KEY= lines are read by tooling)',
            'READ_KEY=contract-probe-read',
            'ANALYTICS_KEY=contract-probe-analytics',
            'UPLOAD_KEY=contract-probe-upload',
            ''
        ) -join "`r`n"
        [System.IO.File]::WriteAllText((Join-Path $script:rsSecrets 'contract-probe.txt'), $secretsText, $script:Env.Utf8NoBom)

        $script:rsOps = Join-Path $script:rsRoot 'ops.local.json'
        Write-JsonFile -Path $script:rsOps -Content ([ordered]@{
            IngestDir    = $script:rsIngest
            IngestPort   = 5000
            IngestHost   = 'logkit.example.invalid'
            DeployRoot   = $script:rsDeployRoot
            RegistryPath = (Join-Path $script:rsRoot 'analytics-registry.json')
            SecretsDir   = $script:rsSecrets
        })

        $script:rsLog = Join-Path (Resolve-Path -LiteralPath 'TestDrive:\').ProviderPath ('rs-log-' + [guid]::NewGuid().ToString('N') + '.txt')
    }

    It 'RefreshSecrets dry run keeps every file byte-identical' {
        $before = Get-TreeSnapshot -Root $script:rsRoot

        Invoke-ScriptLogged -ScriptPath $script:Env.NewProjectScript `
            -Parameters @{ Name = 'contract-probe'; OpsConfig = $script:rsOps; RefreshSecrets = $true } `
            -LogFile $script:rsLog

        Assert-NoTreeMutations -Root $script:rsRoot -Before $before
        Assert-NoSideChannelFiles -Root $script:rsRoot

        $log = Get-TextFile -Path $script:rsLog
        Assert-Equal ($log -match 'RefreshSecrets') $true
        Assert-Equal ($log -match 'Dry run') $true
        Assert-Equal ($log -match 'contract-probe-upload') $false
    }
}

# -----------------------------------------------------------------------------------------------
# 4. Stop-LogKitConsole.ps1 / Stop-LogKitHost 안전 계약
# -----------------------------------------------------------------------------------------------

Describe 'graceful stop safety contracts' {

    BeforeAll {
        if (-not (Get-Command Get-OpsContractEnv -ErrorAction SilentlyContinue)) {
            Import-Module (Join-Path $PSScriptRoot 'OpsContract.Helpers.psm1') -Force -Global
        }
        $script:Env = Get-OpsContractEnv
        Import-Module $script:Env.OpsModulePath -Force -Global
    }

    Context 'Stop-LogKitConsole.ps1' {

        It 'refuses a live process whose executable does not match and leaves it running' {
            $probe = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') `
                -ArgumentList '-NoProfile', '-Command', 'Start-Sleep -Seconds 120' `
                -WindowStyle Hidden -PassThru
            try {
                $wrongExe = Join-Path $env:WINDIR 'System32\cmd.exe'
                Assert-Throws { & $script:Env.StopConsoleScript -ProcessId $probe.Id -ExecutablePath $wrongExe }
                Assert-NotNullOrEmpty (Get-Process -Id $probe.Id -ErrorAction SilentlyContinue)
            } finally {
                Stop-Process -Id $probe.Id -Force -ErrorAction SilentlyContinue
            }
        }

        It 'refuses an executable path that does not exist on disk' {
            $probe = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') `
                -ArgumentList '-NoProfile', '-Command', 'Start-Sleep -Seconds 120' `
                -WindowStyle Hidden -PassThru
            try {
                $ghostExe = Join-Path (New-IsolatedRoot -Prefix 'ghostexe') 'NoSuchHost.exe'
                Assert-Throws { & $script:Env.StopConsoleScript -ProcessId $probe.Id -ExecutablePath $ghostExe }
                Assert-NotNullOrEmpty (Get-Process -Id $probe.Id -ErrorAction SilentlyContinue)
            } finally {
                Stop-Process -Id $probe.Id -Force -ErrorAction SilentlyContinue
            }
        }

        It 'refuses the current process and an empty executable path' {
            Assert-Throws { & $script:Env.StopConsoleScript -ProcessId $PID -ExecutablePath (Get-Process -Id $PID).Path }
            Assert-Throws { & $script:Env.StopConsoleScript -ProcessId 4 -ExecutablePath '' }
        }

        It 'returns quietly for a process that already exited' {
            $probe = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') `
                -ArgumentList '-NoProfile', '-Command', 'exit 0' `
                -WindowStyle Hidden -PassThru
            Wait-Process -Id $probe.Id -Timeout 30 -ErrorAction SilentlyContinue
            Assert-NoThrow { & $script:Env.StopConsoleScript -ProcessId $probe.Id -ExecutablePath (Join-Path $PSHOME 'powershell.exe') }
        }
    }

    Context 'Stop-LogKitHost (port owner verification)' {

        BeforeAll {
            # 임시 TCP 청취자를 자식 powershell 로 띄워 "다른 실행 파일이 소유한 포트" 상황을 만든다.
            $probe = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
            $probe.Start()
            $script:shPort = $probe.LocalEndpoint.Port
            $probe.Stop()

            $listenerScript = '$l = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, ' + $script:shPort + '); $l.Start(); $end = (Get-Date).AddMinutes(5); while ((Get-Date) -lt $end) { Start-Sleep -Milliseconds 500 } $l.Stop()'
            $encoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($listenerScript))
            $script:shProc = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') `
                -ArgumentList '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $encoded `
                -WindowStyle Hidden -PassThru

            $deadline = (Get-Date).AddSeconds(20)
            while ((Get-Date) -lt $deadline) {
                if (Get-NetTCPConnection -LocalPort $script:shPort -State Listen -ErrorAction SilentlyContinue) {
                    break
                }
                Start-Sleep -Milliseconds 200
            }
        }

        AfterAll {
            if ($script:shProc) {
                Stop-Process -Id $script:shProc.Id -Force -ErrorAction SilentlyContinue
            }
        }

        It 'refuses to stop a listener owned by a different executable' {
            Assert-NotNullOrEmpty (Get-NetTCPConnection -LocalPort $script:shPort -State Listen -ErrorAction SilentlyContinue)

            $wrongExe = Join-Path $env:WINDIR 'System32\cmd.exe'
            Assert-Throws { Stop-LogKitHost -Port $script:shPort -ExecutablePath $wrongExe -TimeoutSeconds 5 }

            # 거부 후에도 청취자 프로세스는 살아 있어야 한다(강제 종료 금지).
            Assert-NotNullOrEmpty (Get-Process -Id $script:shProc.Id -ErrorAction SilentlyContinue)
        }

        It 'returns false when nothing listens on the port' {
            $idle = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
            $idle.Start()
            $idlePort = $idle.LocalEndpoint.Port
            $idle.Stop()

            $listening = @(Get-NetTCPConnection -LocalPort $idlePort -State Listen -ErrorAction SilentlyContinue)
            Assert-Equal $listening.Count 0

            $stopped = Stop-LogKitHost -Port $idlePort -ExecutablePath (Join-Path $PSHOME 'powershell.exe') -TimeoutSeconds 2
            Assert-Equal $stopped $false
        }

        It 'rejects an invalid port or empty executable before touching anything' {
            Assert-Throws { Stop-LogKitHost -Port 0 -ExecutablePath (Join-Path $PSHOME 'powershell.exe') }
            Assert-Throws { Stop-LogKitHost -Port 5000 -ExecutablePath '' }
        }
    }
}

# -----------------------------------------------------------------------------------------------
# 5. server/deploy 자동 시작 템플릿 계약
# -----------------------------------------------------------------------------------------------

Describe 'server deploy autostart template contracts' {

    BeforeAll {
        if (-not (Get-Command Get-OpsContractEnv -ErrorAction SilentlyContinue)) {
            Import-Module (Join-Path $PSScriptRoot 'OpsContract.Helpers.psm1') -Force -Global
        }
        $script:Env = Get-OpsContractEnv
    }

    It 'reg template value decodes to the wscript launch.vbs line for a spaced install dir' {
        $regRaw = Get-TextFile -Path $script:Env.RegTemplatePath
        Assert-Equal ($regRaw -match 'Windows Registry Editor Version 5\.00') $true
        Assert-Equal ($regRaw -match '<INSTALL_DIR>') $true
        Assert-Equal ([regex]::IsMatch($regRaw, '[A-Za-z]:\\')) $false

        $match = [regex]::Match($regRaw, '(?m)^"LogKit-LogServer"\s*=\s*"(.+)"\s*$')
        Assert-Equal $match.Success $true

        $spacedDir = [System.IO.Path]::Combine('C:\Program Files', 'LogKit Server')
        $escapedDir = $spacedDir.Replace('\', '\\')
        $inner = $match.Groups[1].Value.Replace('<INSTALL_DIR>', $escapedDir)
        # .reg 문자열 이스케이프 디코딩: \X -> X (\" -> ", \\ -> \)
        $decoded = [regex]::Replace($inner, '\\(.)', '$1')
        Assert-Equal $decoded ('wscript.exe "' + $spacedDir + '\launch.vbs"')
    }

    It 'launch.vbs derives paths from ScriptFullName and BuildPath without hardcoding' {
        $vbs = Get-TextFile -Path $script:Env.VbsTemplatePath
        Assert-Equal ($vbs -match 'WScript\.ScriptFullName') $true
        Assert-Equal ($vbs -match 'BuildPath') $true
        Assert-Equal ($vbs -match '<INSTALL_DIR>') $false
        Assert-Equal ([regex]::IsMatch($vbs, '[A-Za-z]:\\')) $false
    }
}
