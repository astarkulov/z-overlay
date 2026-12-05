# Independent hand-arithmetic check of the worked examples E1-E9 in docs/race-control/07-STRATEGY-MATHEMATICS.md.
# Not production code and not used by tests: test expectations are literals copied from 07. Prints the numbers to compare by eye.
# -DocPath: another copy of 07 to check (used for mutation tests of the E10+ checks). Default: ../07-STRATEGY-MATHEMATICS.md
param([string]$DocPath)
$ErrorActionPreference = 'Stop'
function R2($x) { [math]::Round($x, 2) }
"E1 gap: $(R2 (4013.50 - (4012.30 - 0.005*100.0)))  P_A: $([math]::Round(40 + (4013.5-4012.3)/100, 3))"

$R=14.60; $tin=6000.00; $st0=6014.20; $st1=6042.00; $tout=6065.80
$lane=$tout-$tin; $S=$st1-$st0; $ll=$lane-$R; $ov=$ll-$S
$Tin=104.20+1.5+12.0; $Tout=104.20+($ll-12.0)+2.5; $N=$Tin+$Tout-2*104.20
"E2 lane $(R2 $lane) S $(R2 $S) laneLoss $(R2 $ll) overhead $(R2 $ov) Tin $(R2 $Tin) Tout $(R2 $Tout) N $(R2 $N) extra $(R2 ($N-$ll))"

function Stops($L,$Sh,$a) { $X=$L-($Sh-$a); if ($X -le 0) { 0 } else { [math]::Ceiling($X/$Sh) } }
"E3 stops L=70 a=11: S=26 -> $(Stops 70 26 11); S=27 -> $(Stops 70 27 11); S=28 -> $(Stops 70 28 11); window from now $(26-11)..$(28-11)"

# name, G, nLo, nHi, nMid, Llo, Lhi, Lmid, rhoLo, rhoHi, rhoMid
$cars = @(
  @('A',0, 2,2,2, 57,63,60, 0,0,0),
  @('B',25,1,2,1, 58,58,58, 0,0,0),
  @('C',48,2,2,2, 57,63,60, 0,0,0),
  @('D',70,1,1,1, 57,63,60, 18,22,20))
$mid=@{}; $lo=@{}; $hi=@{}
foreach ($c in $cars) { $mid[$c[0]]=$c[1]+$c[10]+$c[4]*$c[7]; $lo[$c[0]]=$c[1]+$c[8]+$c[2]*$c[5]; $hi[$c[0]]=$c[1]+$c[9]+$c[3]*$c[6] }
$order = $mid.Keys | Sort-Object { $mid[$_] }
"E4 order: $($order -join ',')"
$i=1
foreach ($k in $order) {
  $best=1+@($mid.Keys | Where-Object { $_ -ne $k -and $hi[$_] -lt $lo[$k] }).Count
  $worst=1+@($mid.Keys | Where-Object { $_ -ne $k -and $lo[$_] -lt $hi[$k] }).Count
  "   $k NT mid $($mid[$k]) [$($lo[$k])..$($hi[$k])] net P$i range P$best-P$worst gap +$($mid[$k]-$mid[$order[0]])"; $i++
}

function Crossings($P,$pace,$t0,$stopLap,$loss) {
  $k=[math]::Ceiling($P); if ($k -eq $P) { $k++ }
  $t=$t0+($k-$P)*$pace; $out=@(,@($k,(R2 $t)))
  for ($n=0; $n -lt 6; $n++) { $k++; $t+=$pace; if ($k -eq $stopLap) { $t+=$loss }; $out+=,@($k,(R2 $t)) }
  ,$out
}
function FirstGe($cr,$t) { foreach ($x in $cr) { if ($x[1] -ge $t) { return ,$x } } }
function Fmt($cr) { ($cr | ForEach-Object { "$($_[0])@$($_[1])" }) -join ' ' }
$A=Crossings 33.40 100 3400 -1 0; $B=Crossings 33.10 99 3400 36 55; $C=Crossings 32.95 101 3400 -1 0; $G=Crossings 30.70 110 3400 -1 0
"E5 A: $(Fmt $A)"; "E5 B: $(Fmt $B)"; "E5 C: $(Fmt $C)"; "E5 G: $(Fmt $G)"
$chk=FirstGe $A 3600
"E5 checkered A lap $($chk[0]) at $($chk[1]); B finishes $((FirstGe $B $chk[1]) -join '@'); C finishes $((FirstGe $C $chk[1]) -join '@'); G correct $((FirstGe $G $chk[1]) -join '@'); G wrong-rule $((FirstGe $G 3600) -join '@')"
$chk2=FirstGe $A ($chk[1]+0.001)
"E5 extra-lap rule: checkered lap $($chk2[0]) at $($chk2[1]); B $((FirstGe $B $chk2[1]) -join '@'); C $((FirstGe $C $chk2[1]) -join '@')"

$tE=(20.952-20.30)*104.2; $laneE=14.60+23.40+27.80; $tX=$tE+$laneE
$PX=20.10+$tX/104.0; $PY=19.60+$tX/105.0
"E6 t_entry +$(R2 $tE) lane $(R2 $laneE) t_exit +$(R2 $tX) P_X $([math]::Round($PX,4)) ahead by $([math]::Round(($PX-21.048)*104.0,1)) s; P_Y $([math]::Round($PY,4)) behind by $([math]::Round((21.048-$PY)*105.0,1)) s"

$need=21*3.10-3.0; $Sf=$need/2.6; $full=85/2.6
"E7 fuel need $(R2 $need) L; fuel time $([math]::Round($Sf,1)) s; full $([math]::Round($full,1)) s; saved $([math]::Round($full-$Sf,1)) s; sequential+tyres $([math]::Round($Sf+20,1)) s; simultaneous $([math]::Round([math]::Max($Sf,20),1)) s"
"E8 tyre age range: $(141-128)..$(141-100) laps"

$laps=@(104.31,104.05,104.62,103.98,104.20,109.84,104.12)
$s=$laps | Sort-Object; $m=$s[[int][math]::Floor($s.Count/2)]
$dev=$laps | ForEach-Object { [math]::Abs($_-$m) } | Sort-Object; $mad=$dev[[int][math]::Floor($dev.Count/2)]
$sig=1.4826*$mad; $band=[math]::Max(3*$sig,0.015*$m)
$keep=@($laps | Where-Object { [math]::Abs($_-$m) -le $band })
$ks=$keep | Sort-Object; $m2= if ($ks.Count % 2) { $ks[[int][math]::Floor($ks.Count/2)] } else { ($ks[$ks.Count/2-1]+$ks[$ks.Count/2])/2 }
$last5=$keep[($keep.Count-5)..($keep.Count-1)]; $avg5=($last5 | Measure-Object -Average).Average
"E9 median $m MAD $([math]::Round($mad,3)) sigma $([math]::Round($sig,3)) band $([math]::Round($band,3)) kept $($keep -join ',') median-after $([math]::Round($m2,3)) avg5 $([math]::Round($avg5,3))"

# =====================================================================================================
# E10 and later: edge cases of 07 section 13 (task MATH-06).
# Recomputed from the INPUTS of each example with generic helpers below; no intermediate number is copied
# from the text. Each check rebuilds, from the script's own numbers, the exact expression written in 07
# (for example "ceil(19.95/30) = 1") and requires it to appear in the text of that example (or of its
# part (a)/(b)). A wrong number in a hand-calculation step therefore fails the check, not only a wrong
# final literal. Any mismatch -> exit code 1. E1-E9 above are untouched.
# =====================================================================================================
$inv = [Globalization.CultureInfo]::InvariantCulture
$ND = [string][char]0x2013   # en dash (ranges "P1-P2")
$MD = [string][char]0x2014   # em dash
$MN = [string][char]0x2212   # minus sign
$DOT = [string][char]0x00B7  # middle dot (multiplication)
$GE = [string][char]0x2265; $AR = [string][char]0x2192; $INF = [string][char]0x221E; $ELL3 = [string][char]0x2026
# template tokens used in the expected text fragments below (the script source stays ASCII)
# a few Russian words of 07 that sit between numbers in one expression, written as %uXXXX escapes (the script stays ASCII)
$CY = @{}
foreach ($kv in @(@('again', '%u0421%u043d%u043e%u0432%u0430 %u043d%u0438%u0447%u044c%u044f'), @('both', '%u0443 %u043e%u0431%u043e%u0438%u0445, %u043f%u043e%u0440%u044f%u0434%u043e%u043a'),
                  @('tie', '%u043d%u0438%u0447%u044c%u044f %u0432'), @('order', '%u043f%u043e%u0440%u044f%u0434%u043e%u043a'), @('better', '%u043b%u0443%u0447%u0448%u0435'), @('worse', '%u0445%u0443%u0436%u0435'),
                  @('chk', '%u043a%u043b%u0435%u0442%u0447%u0430%u0442%u044b%u0439'), @('ie', '%u0442%u043e %u0435%u0441%u0442%u044c'), @('in', '%u0432'), @('and', '%u0438'),
                  @('gives', '%u0434%u0430%u0451%u0442 %u043a%u043b%u0435%u0442%u0447%u0430%u0442%u044b%u0439 %u0432'), @('gets', '%u043f%u043e%u043b%u0443%u0447%u0430%u0435%u0442'),
                  @('their', '%u0418%u0445 62-%u0435 %u043f%u0435%u0440%u0435%u0441%u0435%u0447%u0435%u043d%u0438%u044f'), @('lastlap', '%u043f%u043e%u0441%u043b%u0435%u0434%u043d%u0438%u0439 %u043a%u0440%u0443%u0433 %u043d%u0435 %u0434%u043e%u0435%u0437%u0436%u0430%u0435%u0442%u0441%u044f'), @('max', '%u043c%u0430%u043a%u0441%u0438%u043c%u0443%u043c'), @('med', '%u043c%u0435%u0434%u0438%u0430%u043d%u0430'), @('give', '%u0434%u0430%u044e%u0442'), @('plays', '%u0444%u0438%u043d%u0438%u0448%u0438%u0440%u0443%u0435%u0442'))) { $CY[$kv[0]] = [regex]::Unescape($kv[1].Replace('%u', '\u')) }
$LQ = [string][char]0x00AB; $RQ = [string][char]0x00BB   # guillemets
function T([string]$s) { $s = [regex]::Replace($s, '\{cy:([a-z]+)\}', { param($m) $CY[$m.Groups[1].Value] }); $s.Replace('{<<}', $LQ).Replace('{>>}', $RQ).Replace('{-}', $MN).Replace('{.}', $DOT).Replace('{---}', $MD).Replace('{--}', $ND).Replace('{>=}', $GE).Replace('{->}', $AR).Replace('{inf}', $INF).Replace('{...}', $ELL3) }
function Fx([double]$x, [int]$d) { if ([double]::IsPositiveInfinity($x)) { return $INF }; $x.ToString('F' + $d, $inv).Replace('-', $MN) }
function Nm([double]$x) { if ([double]::IsPositiveInfinity($x)) { return $INF }; $x.ToString('0.####', $inv).Replace('-', $MN) }
function Pr($lo, $hi) { if ($lo -eq $hi) { "P$lo" } else { "P$lo$($ND)P$hi" } }
function Med($xs) { $s = @($xs | Sort-Object); $c = $s.Count; if ($c % 2) { [double]$s[($c - 1) / 2] } else { ([double]$s[$c / 2 - 1] + [double]$s[$c / 2]) / 2 } }
function Max2($a, $b) { [math]::Max([double]$a, [double]$b) }

if (-not $DocPath) { $DocPath = Join-Path $PSScriptRoot '..\07-STRATEGY-MATHEMATICS.md' }
$doc = [IO.File]::ReadAllText($DocPath, [Text.Encoding]::UTF8).Replace("`r`n", "`n")
$sec13 = $doc.Substring($doc.IndexOf("`n## 13."))
# text of one example ("E15") or of one of its parts ("E15/b" = the bullet "- (b)" up to the next "- (")
function Get-Block($id) {
  $parts = $id.Split('/')
  $i = $sec13.IndexOf("**$($parts[0]).")
  if ($i -lt 0) { return '' }
  $j = $sec13.IndexOf("`n**E", $i + 4)
  $b = if ($j -lt 0) { $sec13.Substring($i) } else { $sec13.Substring($i, $j - $i) }
  if ($parts.Count -eq 1) { return $b }
  $i = $b.IndexOf("`n- ($($parts[1]))")
  if ($i -lt 0) { return '' }
  $j = $b.IndexOf("`n- (", $i + 4)
  if ($j -lt 0) { $b.Substring($i) } else { $b.Substring($i, $j - $i) }
}
$script:fails = 0; $script:checks = 0
# $frag: the expression as written in 07, built from the script's numbers; it must contain $expected
function Check($id, $what, $actual, $expected, $frag) {
  $script:checks++
  $a = [string]$actual; $e = [string]$expected; $f = T $frag
  $inDoc = (Get-Block $id).Contains($f); $has = $f.Contains($e)
  $st = if ($a -eq $e -and $inDoc -and $has) { 'ok' } else { $script:fails++; 'MISMATCH' }
  "   [$st] $id $what = $a (07: $e)$(if (-not $inDoc) { "  NOT IN TEXT: $f" })$(if (-not $has) { '  fragment lacks the expected literal' })"
}
# a hand-calculation step: the expression rebuilt from the script's numbers must appear in the text
function Step($id, $what, $frag) {
  $script:checks++
  $f = T $frag
  if ((Get-Block $id).Contains($f)) { "   [ok] $id step $what" } else { $script:fails++; "   [MISMATCH] $id step $what  NOT IN TEXT: $f" }
}

# --- generic helpers (07 sections 5.2, 7, 8.2 with the rules of section 13) ---
# remaining stops, distance L to the finish lap, capacity S, stint age a; capacity grows to the age (rule 8)
function X-Of([double]$L, [double]$S, [double]$a) { $Sg = Max2 $S $a; $L - ($Sg - $a) }
function N-Stops([double]$L, [double]$S, [double]$a) { $Sg = Max2 $S $a; [math]::Max(0, [math]::Ceiling((X-Of $L $S $a) / $Sg)) }
# rest of the current pit visit, 07 section 7 (without and with the clamp)
function Rho-Raw([double]$ELL, [double]$t, [double]$tIn, [double]$R, [double]$P, [double]$pIn, [double]$pOut) { $ELL - (($t - $tIn) - $R * ($P - $pIn) / ($pOut - $pIn)) }
function Rho([double]$ELL, [double]$t, [double]$tIn, [double]$R, [double]$P, [double]$pIn, [double]$pOut) { [math]::Max(0.0, (Rho-Raw $ELL $t $tIn $R $P $pIn $pOut)) }
# net time and net position, 07 section 7. Ord = order of the last line crossing at t (rule 4 tie key)
function Get-Net($cars) {
  $rows = foreach ($c in $cars) {
    $nt = { param($k) $c.G + $c.Rho[$k] + $(if ([double]::IsPositiveInfinity($c.N[$k])) { [double]::PositiveInfinity } else { $c.N[$k] * $c.L[$k] }) }
    [pscustomobject]@{ Name = $c.Name; Ord = $c.Ord; Lo = (& $nt 0); Mid = (& $nt 1); Hi = (& $nt 2) }
  }
  $ord = @($rows | Sort-Object @{ e = { [math]::Round($_.Mid, 3) } }, @{ e = { $_.Ord } })
  $res = [ordered]@{}; $pos = 1
  foreach ($r in $ord) {
    $best = 1 + @($rows | Where-Object { $_.Name -ne $r.Name -and $_.Hi -lt $r.Lo }).Count
    $worst = 1 + @($rows | Where-Object { $_.Name -ne $r.Name -and $_.Lo -lt $r.Hi }).Count
    $res[$r.Name] = [pscustomobject]@{ Pos = $pos; Best = $best; Worst = $worst; Mid = $r.Mid; Lo = $r.Lo; Hi = $r.Hi; Gap = $r.Mid - $ord[0].Mid }
    $pos++
  }
  $res
}
function Net-Line($net, $names) { ($names | ForEach-Object { "$_ {---} P$($net[$_].Pos), $(Pr $net[$_].Best $net[$_].Worst)" }) -join '; ' }
function Range-Frag($net, $n) {
  $v = $net[$n]
  $w = "worst = ``1 + #{lo < $(Nm $v.Hi)}`` = $($v.Worst)"
  if ([double]::IsPositiveInfinity($v.Hi)) { $w = "worst = $($v.Worst)" }
  "${n}: best = ``1 + #{hi < $(Nm $v.Lo)}`` = $($v.Best)"
  $w
}
# line crossings from t0: rho to the first crossing (rule 2), planned stop losses on their laps (rule 11)
function Get-Crossings($car, [double]$t0, [double]$tEnd) {
  $k = [math]::Floor($car.P) + 1
  $tau = $t0 + ($k - $car.P) * $car.Pace + $car.Rho
  if ($car.Stops.ContainsKey([int]$k)) { $tau += $car.Stops[[int]$k] }
  $out = @(, @($k, $tau))
  while ($tau -lt $tEnd) { $k++; $tau += $car.Pace; if ($car.Stops.ContainsKey([int]$k)) { $tau += $car.Stops[[int]$k] }; $out += , @($k, $tau) }
  , $out
}
# progress at T (rule 3): from the state (t0, P) to the first crossing, then between crossings
function Get-ProgressAt($car, $cr, [double]$t0, [double]$T) {
  $pk = $null; $pt = $t0
  foreach ($x in $cr) {
    if ($x[1] -ge $T) {
      if ($null -eq $pk) { return [pscustomobject]@{ P = $car.P + ($x[0] - $car.P) * ($T - $t0) / ($x[1] - $t0); FromState = $true; P0 = $car.P; K0 = $null; T0 = $t0; K1 = $x[0]; T1 = $x[1]; At = $T } }
      return [pscustomobject]@{ P = $pk + ($T - $pt) / ($x[1] - $pt); FromState = $false; P0 = $car.P; K0 = $pk; T0 = $pt; K1 = $x[0]; T1 = $x[1]; At = $T }
    }
    $pk = $x[0]; $pt = $x[1]
  }
}
# the expression of 07 for P_i(T_exp): "71.50 + 0.50*100/110 = 71.9545" or "72 + (7230 - 7145.00)/100 = 72.8500"
function P-Frag($pa, [int]$d) {
  if ($pa.FromState) { "$(Fx $pa.P0 2) + $(Fx ($pa.K1 - $pa.P0) 2){.}$(Nm ($pa.At - $pa.T0))/$(Nm ($pa.T1 - $pa.T0)) = $(Fx $pa.P $d)" }
  else { "$($pa.K0) + ($(Nm $pa.At) {-} $(Fx $pa.T0 2))/$(Nm ($pa.T1 - $pa.T0)) = $(Fx $pa.P $d)" }
}
# timed race finish (07 sections 8.1/8.2 with rule 3). $FixedLeader = name -> the WRONG rule "leader fixed in advance"
function Invoke-Finish($cars, [double]$t0, [double]$Texp, [switch]$ExtraLap, [string]$FixedLeader) {
  $cr = @{}; $pT = @{}; $pa = @{}
  foreach ($c in $cars) { $cr[$c.Name] = Get-Crossings $c $t0 ($Texp + 500); $pa[$c.Name] = Get-ProgressAt $c $cr[$c.Name] $t0 $Texp; $pT[$c.Name] = $pa[$c.Name].P }
  if ($FixedLeader) {
    $first = @($cr[$FixedLeader] | Where-Object { $_[1] -ge $Texp })[0]
    $chk = $first[1]; $K = $first[0]
  } else {
    $K = [math]::Ceiling(($pT.Values | Measure-Object -Maximum).Maximum)
    if ($ExtraLap) { $K++ }
    $chk = (@($cars | ForEach-Object { @($cr[$_.Name] | Where-Object { $_[0] -eq $K }) } | Where-Object { $null -ne $_ } | ForEach-Object { $_[1] }) | Measure-Object -Minimum).Minimum
  }
  $fin = foreach ($c in $cars) {
    $f = @($cr[$c.Name] | Where-Object { $_[1] -ge $chk })[0]
    $lastLap = if ($c.ContainsKey('LastLap')) { $c.LastLap } else { [math]::Floor($c.P) }
    $lastT = if ($c.ContainsKey('LastTime')) { $c.LastTime } else { $t0 - ($c.P - [math]::Floor($c.P)) * $c.Pace }
    [pscustomobject]@{ Name = $c.Name; Laps = $f[0]; Time = $f[1]; LastLap = $lastLap; LastTime = $lastT }
  }
  # rule 4: (laps desc, finish time asc), tie -> last line crossing at t (more laps, then earlier)
  $ord = @($fin | Sort-Object @{ e = { $_.Laps }; Descending = $true }, @{ e = { [math]::Round($_.Time, 3) } }, @{ e = { $_.LastLap }; Descending = $true }, @{ e = { $_.LastTime } })
  [pscustomobject]@{ K = $K; Chk = $chk; Order = ($ord.Name -join ', '); Fin = $ord; PT = $pT; PA = $pa; Cr = $cr }
}
function Fin-Of($r, $name) { $f = @($r.Fin | Where-Object { $_.Name -eq $name })[0]; "$($f.Laps)@$(Fx $f.Time 2)" }
function Cr-List($r, $name, [int]$from, [int]$to) { (@($r.Cr[$name] | Where-Object { $_[0] -ge $from -and $_[0] -le $to }) | ForEach-Object { "$($_[0])@$(Fx $_[1] 2)" }) -join ', ' }
function Cr-At($r, $name, [int]$k) { @($r.Cr[$name] | Where-Object { $_[0] -eq $k })[0][1] }
# first crossing written as "71@`7000 + 0.05*100 + 40 = 7045.00`" (rho or a stop loss shown when present)
function First-Frag($car, $r, [double]$t0) {
  $k = [math]::Floor($car.P) + 1; $add = $car.Rho + $(if ($car.Stops.ContainsKey([int]$k)) { $car.Stops[[int]$k] } else { 0 })
  "$k@``$(Nm $t0) + $(Fx ($k - $car.P) 2){.}$(Nm $car.Pace)$(if ($add -gt 0) { " + $(Nm $add)" }) = $(Fx (Cr-At $r $car.Name $k) 2)``"
}

"--- E10 and later (07 section 13) ---"

# E10: current pit counted once (case 1) and never negative (case 2)
$ELL = @(47.20, 51.20, 55.20); $Lst = @(57.0, 60.0, 63.0)
$tIn = 5000.00; $pIn = 47.95; $pOutMed = 48.05; $Rsec = 14.60; $PD = 47.99
$t1 = 5030.00; $t2 = 5070.00; $G1 = 70.00
$Kfin = 98; $Sd = Med @(30, 30); $prevExit = 19.95
$frac = ($PD - $pIn) / ($pOutMed - $pIn); $norm = $Rsec * $frac
$lost1 = ($t1 - $tIn) - $norm; $lost2 = ($t2 - $tIn) - $norm
$rho1 = @($ELL | ForEach-Object { Rho $_ $t1 $tIn $Rsec $PD $pIn $pOutMed })
$rho2 = @($ELL | ForEach-Object { Rho $_ $t2 $tIn $Rsec $PD $pIn $pOutMed })
$raw2 = Rho-Raw $ELL[1] $t2 $tIn $Rsec $PD $pIn $pOutMed; $raw2hi = Rho-Raw $ELL[2] $t2 $tIn $Rsec $PD $pIn $pOutMed
$X10 = X-Of ($Kfin - $pOutMed) $Sd 0; $nOk = N-Stops ($Kfin - $pOutMed) $Sd 0     # rule 1: new stint starts at p_out, a = 0
$aOld = $PD - $prevExit; $Xbad = X-Of ($Kfin - $PD) $Sd $aOld; $nBad = N-Stops ($Kfin - $PD) $Sd $aOld   # wrong: the visit is still a future stop
$R1 = @(0..2 | ForEach-Object { $rho1[$_] + $nOk * $Lst[$_] }); $R1bad = $rho1[1] + $nBad * $Lst[1]; $NT1 = $G1 + $R1[1]
$G2 = $G1 + ($t2 - $t1)                                                         # standing still: G grows 1:1
$R2 = @(0..2 | ForEach-Object { $rho2[$_] + $nOk * $Lst[$_] }); $NT2 = $G2 + $R2[1]; $NTun = $G2 + $raw2 + $nOk * $Lst[1]
"E10 rho(5030) $(Fx $rho1[1] 2) [$(Fx $rho1[0] 2)..$(Fx $rho1[2] 2)]  X $(Fx $X10 2) n $nOk (wrong $nBad)  R $(Fx $R1[1] 2) [$(Fx $R1[0] 2)..$(Fx $R1[2] 2)] (wrong $(Fx $R1bad 2))  NT $(Fx $NT1 2)"
"E10 rho(5070) $(Fx $rho2[1] 2) [$(Fx $rho2[0] 2)..$(Fx $rho2[2] 2)] raw $(Fx $raw2 2)  R $(Fx $R2[1] 2)  G $(Fx $G2 2)  NT $(Fx $NT2 2)  dNT $(Fx ($NT2 - $NT1) 2)  NT-unclipped $(Fx $NTun 2)"
Step 'E10' 'fraction' "($(Fx $PD 2) {-} $(Fx $pIn 2))/($(Fx $pOutMed 2) {-} $(Fx $pIn 2)) = $(Fx $frac 1)"
Step 'E10' 'normal time' "$(Fx $Rsec 2) {.} $(Fx $frac 1) = $(Fx $norm 2)"
Step 'E10' 'lost at 5030' "$(Fx ($t1 - $tIn) 2) {-} $(Fx $norm 2) = $(Fx $lost1 2)"
Check 'E10' 'rho(5030)' (Fx $rho1[1] 2) '27.04' "max(0, $(Fx $ELL[1] 2) {-} $(Fx $lost1 2)) = $(Fx $rho1[1] 2)"
Check 'E10' 'rho(5030) range' "$(Fx $rho1[0] 2)..$(Fx $rho1[2] 2)" '23.04..31.04' "[$(Fx $rho1[0] 2)..$(Fx $rho1[2] 2)]"
Check 'E10' 'X' (Fx $X10 2) '19.95' "X = $Kfin {-} $(Fx $pOutMed 2) {-} $(Nm $Sd) = $(Fx $X10 2)"
Check 'E10' 'remaining stops' $nOk '1' "n = ceil($(Fx $X10 2)/$(Nm $Sd)) = $nOk"
Check 'E10' 'R(5030)' (Fx $R1[1] 2) '87.04' "R = $(Fx $rho1[1] 2) + $nOk{.}$(Nm $Lst[1]) = $(Fx $R1[1] 2)"
Check 'E10' 'R(5030) range' "$(Fx $R1[0] 2)..$(Fx $R1[2] 2)" '80.04..94.04' "[$(Fx $rho1[0] 2) + $(Nm ($nOk * $Lst[0])) .. $(Fx $rho1[2] 2) + $(Nm ($nOk * $Lst[2]))] = [$(Fx $R1[0] 2)..$(Fx $R1[2] 2)]"
Check 'E10' 'NT(5030)' (Fx $NT1 2) '157.04' "NT = $(Fx $G1 2) + $(Fx $R1[1] 2) = $(Fx $NT1 2)"
Step 'E10' 'wrong: age' "a = $(Fx $PD 2) {-} $(Fx $prevExit 2) = $(Fx $aOld 2)"
Step 'E10' 'wrong: X' "X = ($Kfin {-} $(Fx $PD 2)) {-} ($(Nm $Sd) {-} $(Fx $aOld 2)) = $(Fx $Xbad 2)"
Step 'E10' 'wrong: n' "n = ceil($(Fx $Xbad 2)/$(Nm $Sd)) = $nBad"
Check 'E10' 'R double-counted' (Fx $R1bad 2) '147.04' "R = $(Fx $rho1[1] 2) + $nBad{.}$(Nm $Lst[1]) = $(Fx $R1bad 2)"
Step 'E10' 'lost at 5070' "$(Fx ($t2 - $tIn) 2) {-} $(Fx $norm 2) = $(Fx $lost2 2)"
Check 'E10' 'rho(5070) raw' (Fx $raw2 2) "$($MN)12.96" "$(Fx $ELL[1] 2) {-} $(Fx $lost2 2) = $(Fx $raw2 2)"
Check 'E10' 'rho(5070) range' "$(Fx $rho2[0] 2)..$(Fx $rho2[2] 2)" '0.00..0.00' "[$(Fx $rho2[0] 2)..$(Fx $rho2[2] 2)]"
Step 'E10' 'rho(5070) hi clipped' "$(Fx $ELL[2] 2) {-} $(Fx $lost2 2) $(if ($raw2hi -lt 0) { '<' } else { '>=' }) 0"
Step 'E10' 'G(5070)' "$(Fx $G1 2) + $(Fx ($t2 - $t1) 2) = $(Fx $G2 2)"
Step 'E10' 'R(5070)' "R = $(Nm $rho2[1]) + $(Nm ($nOk * $Lst[1])) = $(Fx $R2[1] 2)"
Check 'E10' 'NT(5070)' (Fx $NT2 2) '170.00' "NT = $(Fx $NT2 2)"
Check 'E10' 'NT growth' (Fx ($NT2 - $NT1) 2) '12.96' "``$(Fx ($NT2 - $NT1) 2)``"
Step 'E10' 'excess' "$(Fx $lost2 2) {-} $(Fx $ELL[1] 2)"
Check 'E10' 'NT without clamp' (Fx $NTun 2) '157.04' "$(Fx $G2 2) {-} $(Fx (-$raw2) 2) + $(Nm ($nOk * $Lst[1])) = $(Fx $NTun 2)"

# E11: checkered by the absolute leader by progress, not by CarIdxPosition during a pit (case 3)
$cA = @{ Name = 'A'; P = 70.95; Pace = 100.0; Rho = 40.0; Stops = @{} }
$cB = @{ Name = 'B'; P = 70.70; Pace = 101.0; Rho = 0.0; Stops = @{} }
$r = Invoke-Finish @($cA, $cB) 7000 (7000 + 230)
$w = Invoke-Finish @($cA, $cB) 7000 (7000 + 230) -FixedLeader 'A'
"E11 P(T_exp): A $(Fx $r.PT['A'] 4) B $(Fx $r.PT['B'] 4)  K $($r.K) chk $(Fx $r.Chk 2)  A $(Fin-Of $r 'A') B $(Fin-Of $r 'B') order $($r.Order)  | wrong (CarIdxPosition A): chk $(Fx $w.Chk 2) A $(Fin-Of $w 'A') B $(Fin-Of $w 'B')"
Step 'E11' 'A crossings' "A: $(First-Frag $cA $r 7000), $(Cr-List $r 'A' 72 73)"
Step 'E11' 'B crossings' "B: $(First-Frag $cB $r 7000), $(Cr-List $r 'B' 72 74)"
Check 'E11' 'P_A(T_exp)' (Fx $r.PT['A'] 4) '72.8500' "P_A = $(P-Frag $r.PA['A'] 4)"
Check 'E11' 'P_B(T_exp)' (Fx $r.PT['B'] 4) '72.9772' "P_B = $(P-Frag $r.PA['B'] 4)"
Check 'E11' 'K' $r.K '73' "K = ceil($(Fx (($r.PT.Values | Measure-Object -Maximum).Maximum) 4)) = $($r.K)"
Check 'E11' 'checkered' (Fx $r.Chk 2) '7232.30' "B {cy:in} $(Fx $r.Chk 2). A {cy:plays}"
Check 'E11' 'B finish' (Fin-Of $r 'B') '73@7232.30' "B {---} ``$(Fin-Of $r 'B')``, A {---} ``$(Fin-Of $r 'A')``"
Check 'E11' 'A finish' (Fin-Of $r 'A') '73@7245.00' "A {---} ``$(Fin-Of $r 'A')``"
Step 'E11' 'wrong checkered' "{cy:chk} {cy:in} $(Fx $w.Chk 2), B {cy:plays}"
Check 'E11' 'wrong B finish' (Fin-Of $w 'B') '74@7333.30' "B {cy:plays} ``$(Fin-Of $w 'B')`` {---} "

# E12: leader changes in the last lap before 0 (a) and after 0 before the line (b) (case 4)
$cA = @{ Name = 'A'; P = 71.50; Pace = 100.0; Rho = 0.0; Stops = @{ 72 = 60.0 } }
$cB = @{ Name = 'B'; P = 71.40; Pace = 101.0; Rho = 0.0; Stops = @{} }
$r = Invoke-Finish @($cA, $cB) 7000 7100
$w = Invoke-Finish @($cA, $cB) 7000 7100 -FixedLeader 'A'
$x = Invoke-Finish @($cA, $cB) 7000 7100 -ExtraLap
"E12a P(T_exp): A $(Fx $r.PT['A'] 4) B $(Fx $r.PT['B'] 4)  K $($r.K) chk $(Fx $r.Chk 2)  B $(Fin-Of $r 'B') A $(Fin-Of $r 'A')  | wrong (leader fixed now = A): A $(Fin-Of $w 'A') B $(Fin-Of $w 'B')  | +1 lap: B $(Fin-Of $x 'B') A $(Fin-Of $x 'A')"
Step 'E12/a' 'crossings' "A {---} $(First-Frag $cA $r 7000), $(Cr-List $r 'A' 73 74); B {---} $(First-Frag $cB $r 7000), $(Cr-List $r 'B' 73 74)"
Check 'E12/a' 'P_A(T_exp)' (Fx $r.PT['A'] 4) '71.9545' "P_A = $(P-Frag $r.PA['A'] 4)"
Check 'E12/a' 'P_B(T_exp)' (Fx $r.PT['B'] 4) '72.3901' "P_B = $(P-Frag $r.PA['B'] 4)"
Check 'E12/a' 'K' $r.K '73' "``K = $($r.K)``"
Check 'E12/a' 'B finish' (Fin-Of $r 'B') '73@7161.60' "B {---} ``$(Fin-Of $r 'B')``, A {---} ``$(Fin-Of $r 'A')``"
Check 'E12/a' 'A finish' (Fin-Of $r 'A') '73@7210.00' "A {---} ``$(Fin-Of $r 'A')``"
Check 'E12/a' 'wrong A finish' (Fin-Of $w 'A') '72@7110.00' "A {cy:gets} ``$(Fin-Of $w 'A')`` {---} "
Check 'E12/a' '+1 lap B' (Fin-Of $x 'B') '74@7262.60' "``K + 1 = $($x.K)``): B {---} ``$(Fin-Of $x 'B')``, A {---} ``$(Fin-Of $x 'A')``"
Check 'E12/a' '+1 lap A' (Fin-Of $x 'A') '74@7310.00' "A {---} ``$(Fin-Of $x 'A')``"
$cA = @{ Name = 'A'; P = 72.20; Pace = 100.0; Rho = 0.0; Stops = @{ 73 = 60.0 } }
$cB = @{ Name = 'B'; P = 71.70; Pace = 100.0; Rho = 0.0; Stops = @{} }
$r = Invoke-Finish @($cA, $cB) 7000 7100
$lead = if ($r.PT['A'] -gt $r.PT['B']) { 'A' } else { 'B' }
$w = Invoke-Finish @($cA, $cB) 7000 7100 -FixedLeader $lead
$diff = [math]::Abs($r.PT['A'] - $r.PT['B'])
"E12b P(T_exp): A $(Fx $r.PT['A'] 4) B $(Fx $r.PT['B'] 4) (diff $(Fx $diff 4))  K $($r.K) chk $(Fx $r.Chk 2)  B $(Fin-Of $r 'B') A $(Fin-Of $r 'A')  | literal 8.2 (leader at T_exp = $lead): A $(Fin-Of $w 'A') B $(Fin-Of $w 'B')"
Step 'E12/b' 'crossings' "A {---} $(First-Frag $cA $r 7000); B {---} $(Cr-List $r 'B' 72 74)"
Check 'E12/b' 'P_A(T_exp)' (Fx $r.PT['A'] 4) '72.7714' "P_A = $(P-Frag $r.PA['A'] 4)"
Check 'E12/b' 'P_B(T_exp)' (Fx $r.PT['B'] 4) '72.7000' "P_B = $(P-Frag $r.PA['B'] 4)"
Check 'E12/b' 'ambiguity margin' (Fx $diff 4) '0.0714' "$(Fx $diff 4) $(if ($diff -gt 0.02) { '>' } else { '<=' }) 0.02"
Check 'E12/b' 'B finish' (Fin-Of $r 'B') '73@7130.00' "B {---} ``$(Fin-Of $r 'B')``, A {---} ``$(Fin-Of $r 'A')``"
Check 'E12/b' 'A finish' (Fin-Of $r 'A') '73@7140.00' "A {---} ``$(Fin-Of $r 'A')``"
Check 'E12/b' 'literal 8.2 B finish' (Fin-Of $w 'B') '74@7230.00' "{cy:gives} $(Fx $w.Chk 2) {cy:and} B {---} ``$(Fin-Of $w 'B')``:"
# consistency: the rule 3 reproduces E5 (A, C, B; checkered 36 laps at 3660)
$e5 = Invoke-Finish @(@{ Name = 'A'; P = 33.40; Pace = 100.0; Rho = 0.0; Stops = @{} }, @{ Name = 'B'; P = 33.10; Pace = 99.0; Rho = 0.0; Stops = @{ 36 = 55.0 } }, @{ Name = 'C'; P = 32.95; Pace = 101.0; Rho = 0.0; Stops = @{} }) 3400 3600
"E5 under rule 3: K $($e5.K) chk $(Fx $e5.Chk 2) order $($e5.Order) (must equal E5: 36, 3660.00, A, C, B)"
$script:checks++; if ($e5.K -ne 36 -or $e5.Order -ne 'A, C, B') { $script:fails++; "   [MISMATCH] E5 under rule 3" }

# E13: equal predicted finish times and the tie rule, the same in every scenario (case 5)
$base = @(@{ Name = 'A'; P = 60.90; c = 100.0; s = 0.10; LastLap = 60; LastTime = 4910.00 },
          @{ Name = 'C'; P = 60.245; c = 100.0; s = 0.10; LastLap = 60; LastTime = 4975.50 },
          @{ Name = 'D'; P = 60.10; c = 95.0; s = 0.10; LastLap = 60; LastTime = 4990.50 })
# pace of car $b in a scenario of 07 section 8.3: "i better" = P_lo for i and P_hi for the others (own delta each)
function Pace-Of($b, $focus, $dir) { $d = Max2 (0.002 * $b.c) $b.s; if (-not $focus) { $b.c } elseif ($b.Name -eq $focus) { $b.c + $dir * $d } else { $b.c - $dir * $d } }
function Run-Scen($focus, $dir) {
  $cars = foreach ($b in $base) { @{ Name = $b.Name; P = $b.P; Pace = (Pace-Of $b $focus $dir); Rho = 0.0; Stops = @{}; LastLap = $b.LastLap; LastTime = $b.LastTime } }
  $r = Invoke-Finish $cars 5000 5150
  $r | Add-Member -NotePropertyName Paces -NotePropertyValue (@{ A = (Pace-Of $base[0] $focus $dir); C = (Pace-Of $base[1] $focus $dir); D = (Pace-Of $base[2] $focus $dir) }) -PassThru
}
$runs = [ordered]@{ 'central' = Run-Scen $null 0 }
foreach ($b in $base) { $runs["$($b.Name) better"] = Run-Scen $b.Name (-1); $runs["$($b.Name) worse"] = Run-Scen $b.Name 1 }
$posBy = @{}; foreach ($b in $base) { $posBy[$b.Name] = @() }
foreach ($k in $runs.Keys) {
  $o = $runs[$k].Order -split ', '
  for ($i = 0; $i -lt $o.Count; $i++) { $posBy[$o[$i]] += ($i + 1) }
  "E13 $($k.PadRight(9)) paces A $(Fx $runs[$k].Paces.A 2) C $(Fx $runs[$k].Paces.C 2) D $(Fx $runs[$k].Paces.D 2)  chk $(Fx $runs[$k].Chk 2)  C $(Fin-Of $runs[$k] 'C') D $(Fin-Of $runs[$k] 'D') -> $($runs[$k].Order)"
}
$c0 = $runs['central']; $K13 = $c0.K; $bC = $base[1]; $bD = $base[2]
$tC = Cr-At $c0 'C' $K13; $tD = Cr-At $c0 'D' $K13
Check 'E13' 'checkered' (Fx $c0.Chk 2) '5210.00' "A: $(Cr-List $c0 'A' 61 63); ``P_A(T_exp) = $(Fx $c0.PT['A'] 2)``, ``K = $K13``, {cy:chk} $(Fx $c0.Chk 2);"
$l2 = "C: ``5000 + ($K13 {-} $(Fx $bC.P 3)){.}$(Nm $bC.c) = $(Fx $tC 2)``, {cy:ie} ``$(Fin-Of $c0 'C')``; D: ``5000 + ($K13 {-} $(Fx $bD.P 2)){.}$(Nm $bD.c) = $(Fx $tD 2)``, {cy:ie} ``$(Fin-Of $c0 'D')``. {cy:their} ($(Fx (Cr-At $c0 'C' ($K13 - 1)) 2) {cy:and} $(Fx (Cr-At $c0 'D' ($K13 - 1)) 2))"
Check 'E13' 'C finish' (Fin-Of $c0 'C') '63@5275.50' $l2
Check 'E13' 'D finish' (Fin-Of $c0 'D') '63@5275.50' $l2
Check 'E13' 'central order' $c0.Order 'A, C, D' "**$($c0.Order)**"
function Tie-Ok($r) { if ((Fin-Of $r 'C') -ne (Fin-Of $r 'D')) { $script:fails++; "   [MISMATCH] E13 C and D must tie here" } }
$ab = $runs['A better']; Tie-Ok $ab
$s1 = "{<<}A {cy:better}{>>} (A $(Fx $ab.Paces.A 2); C $(Fx $ab.Paces.C 2), D $(Fx $ab.Paces.D 2)): C {---} ``$(Fx ($K13 - $bC.P) 3){.}$(Fx $ab.Paces.C 2) = $(Fx ((Cr-At $ab 'C' $K13) - 5000) 3)``, D {---} ``$(Fx ($K13 - $bD.P) 1){.}$(Fx $ab.Paces.D 2) = $(Fx ((Cr-At $ab 'D' $K13) - 5000) 3)``. {cy:again}, ``$(Fin-Of $ab 'C')`` {cy:both} $($ab.Order);"
Check 'E13' 'A better: tie' (Fin-Of $ab 'C') '63@5276.05' $s1
Check 'E13' 'A better: order' $ab.Order 'A, C, D' $s1
$aw = $runs['A worse']; Tie-Ok $aw
$s2 = "{<<}A {cy:worse}{>>} (A $(Fx $aw.Paces.A 2); C $(Fx $aw.Paces.C 2), D $(Fx $aw.Paces.D 2)): {cy:tie} $(Fx (Cr-At $aw 'C' $K13) 2), {cy:order} $($aw.Order);"
Check 'E13' 'A worse: tie time' (Fx (Cr-At $aw 'C' $K13) 2) '5274.95' $s2
Check 'E13' 'A worse: order' $aw.Order 'A, C, D' $s2
$cb = $runs['C better']; $cw = $runs['C worse']; $db = $runs['D better']; $dw = $runs['D worse']
$s3 = "{<<}C {cy:better}{>>} {---} $($cb.Order); {<<}C {cy:worse}{>>} (C $(Fx $cw.Paces.C 2), D $(Fx $cw.Paces.D 2)) {---} $($cw.Order); {<<}D {cy:better}{>>} {---} $($db.Order); {<<}D {cy:worse}{>>} {---} $($dw.Order)."
Check 'E13' 'C worse order' $cw.Order 'A, D, C' $s3
Check 'E13' 'D better order' $db.Order 'A, D, C' $s3
$r13 = foreach ($n in 'A', 'C', 'D') { $m = $posBy[$n] | Measure-Object -Minimum -Maximum; "$n {---} $(Pr $m.Minimum $m.Maximum)" }
Check 'E13' 'position ranges' ((T ($r13 -join '; '))) (T "A {---} P1; C {---} P2{--}P3; D {---} P2{--}P3") ($r13 -join '; ')

# E14: overlapping net ranges, tie of NT mid, positions only inside the class (cases 6, 12)
$gt3 = @(
  @{ Name = 'J'; Ord = 1; G = 0.0; N = @(2, 2, 2); L = $Lst; Rho = @(0, 0, 0) },
  @{ Name = 'F'; Ord = 2; G = 30.0; N = @(1, 1, 1); L = $Lst; Rho = @(0, 0, 0) },
  @{ Name = 'H'; Ord = 3; G = 60.0; N = @(1, 1, 1); L = $Lst; Rho = @(0, 0, 0) })
$q = @{ Name = 'Q'; Ord = 0; G = 0.0; N = @(1, 1, 1); L = $Lst; Rho = @(0, 0, 0) }   # GTP class leader (its own G)
$net = Get-Net $gt3; $mixed = Get-Net ($gt3 + , $q)
foreach ($k in $net.Keys) { $v = $net[$k]; "E14 $k NT $(Nm $v.Mid) [$(Nm $v.Lo)..$(Nm $v.Hi)] net P$($v.Pos) +$(Nm $v.Gap) range $(Pr $v.Best $v.Worst)" }
"E14 wrong (GTP car Q mixed in): " + (($mixed.Keys | ForEach-Object { "$_ P$($mixed[$_].Pos)" }) -join ', ')
foreach ($c in $gt3) { $v = $net[$c.Name]; Step 'E14' "NT $($c.Name)" "$($c.Name) {---} ``$(Nm $c.G) + $($c.N[1]){.}$(Nm $c.L[1]) = $(Nm $v.Mid) [$(Nm $v.Lo)..$(Nm $v.Hi)]``" }
Step 'E14' 'net positions' "F {---} P$($net['F'].Pos), J {---} P$($net['J'].Pos) (+$(Nm $net['J'].Gap)), H {---} P$($net['H'].Pos) (+$(Nm $net['H'].Gap))"
foreach ($n in 'F', 'J', 'H') { foreach ($fr in (Range-Frag $net $n)) { Step 'E14' "range $n" $fr } }
Check 'E14' 'result' (T (Net-Line $net @('F', 'J', 'H'))) (T 'F {---} P1, P1; J {---} P2, P2{--}P3; H {---} P3, P2{--}P3') (Net-Line $net @('F', 'J', 'H'))
Check 'E14' 'mixed (wrong)' (T (($mixed.Keys | ForEach-Object { "$_ {---} P$($mixed[$_].Pos)" }) -join ', ')) (T 'Q {---} P1, F {---} P2, J {---} P3, H {---} P4') (($mixed.Keys | ForEach-Object { "$_ {---} P$($mixed[$_].Pos)" }) -join ', ')
Step 'E14' 'NT_Q' "NT_Q = $(Nm $mixed['Q'].Mid)"

# E15: unknown strategy of one and of several rivals does not improve their position (case 7)
$Lrem = 40; $sameModel = @(26, 27, 28)     # full stints of car W = same model as U1, U2
function N3($stints, $a) { $lo = ($stints | Measure-Object -Minimum).Minimum; $hi = ($stints | Measure-Object -Maximum).Maximum; @((N-Stops $Lrem $hi $a), (N-Stops $Lrem (Med $stints) $a), (N-Stops $Lrem $lo $a)) }
function N3-Frag($name, $stints, $a) {
  $lo = ($stints | Measure-Object -Minimum).Minimum; $hi = ($stints | Measure-Object -Maximum).Maximum; $md = Med $stints
  $n = N3 $stints $a
  "${name}: ``n($(Nm $hi)) = ceil(($Lrem {-} $(Nm ((Max2 $hi $a) - $a)))/$(Nm $hi)) = $($n[0])``, ``n($(Nm $md)) = ceil($(Nm (X-Of $Lrem $md $a))/$(Nm $md)) = $($n[1])``" ,
  "``n($(Nm $lo)) = ceil($(Nm (X-Of $Lrem $lo $a))/$(Nm $lo)) = $($n[2])`` {->} ``$($n[1]) ($($n[0]){--}$($n[2]))``"
}
$nK = N3 $sameModel 20; $nU1 = N3 $sameModel 14; $nU2 = N3 $sameModel 3
"E15 n: W $($nK -join '/')  U1 $($nU1 -join '/')  U2 $($nU2 -join '/')  (lo/mid/hi)"
$cls = @(
  @{ Name = 'W'; Ord = 1; G = 0.0; N = $nK; L = $Lst; Rho = @(0, 0, 0) },
  @{ Name = 'O'; Ord = 2; G = 45.0; N = @(1, 1, 1); L = $Lst; Rho = @(0, 0, 0) },
  @{ Name = 'U1'; Ord = 3; G = 50.0; N = $nU1; L = $Lst; Rho = @(0, 0, 0) },
  @{ Name = 'U2'; Ord = 5; G = 95.0; N = $nU2; L = $Lst; Rho = @(0, 0, 0) })
$naive = @($cls | ForEach-Object { $h = $_.Clone(); if ($h.Name -like 'U*') { $h.N = @(0, 0, 0) }; $h })
$net = Get-Net $cls; $nv = Get-Net $naive
foreach ($k in $net.Keys) { $v = $net[$k]; "E15a $k NT $(Nm $v.Mid) [$(Nm $v.Lo)..$(Nm $v.Hi)] net P$($v.Pos) range $(Pr $v.Best $v.Worst)" }
"E15a naive 0 stops: " + (($nv.Keys | ForEach-Object { "$_ P$($nv[$_].Pos) $(Pr $nv[$_].Best $nv[$_].Worst)" }) -join ', ')
foreach ($fr in (N3-Frag 'W' $sameModel 20)) { Step 'E15/a' 'n W' $fr }
foreach ($fr in (N3-Frag 'U1' $sameModel 14)) { Step 'E15/a' 'n U1' $fr }
foreach ($fr in (N3-Frag 'U2' $sameModel 3)) { Step 'E15/a' 'n U2' $fr }
Check 'E15/a' 'n U1' "$($nU1[1]) ($($nU1[0])$ND$($nU1[2]))" "1 (1$($ND)2)" "``$($nU1[1]) ($($nU1[0]){--}$($nU1[2]))``"
foreach ($n in 'W', 'O', 'U2') { $v = $net[$n]; Step 'E15/a' "NT $n" "$n {---} ``$(Nm $v.Mid) [$(Nm $v.Lo)..$(Nm $v.Hi)]``" }
$v = $net['U1']
Check 'E15/a' 'U1 NT' "$(Nm $v.Mid) [$(Nm $v.Lo)..$(Nm $v.Hi)]" '110 [107..176]' "U1 {---} ``50 + $($nU1[1]){.}60 = $(Nm $v.Mid) [$(Nm $v.Lo)..$(Nm $v.Hi)]`` (``lo = 50 + $($nU1[0]){.}57``, ``hi = 50 + $($nU1[2]){.}63``)"
foreach ($n in 'O', 'U1', 'W', 'U2') { foreach ($fr in (Range-Frag $net $n)) { Step 'E15/a' "range $n" $fr } }
Check 'E15/a' 'result' (T (Net-Line $net @('O', 'U1', 'W', 'U2'))) (T 'O {---} P1, P1{--}P2; U1 {---} P2, P1{--}P4; W {---} P3, P2{--}P3; U2 {---} P4, P3{--}P4') (Net-Line $net @('O', 'U1', 'W', 'U2'))
$naiveTxt = "U1 {---} P$($nv['U1'].Pos), $(Pr $nv['U1'].Best $nv['U1'].Worst); U2 {---} P$($nv['U2'].Pos); O {---} P$($nv['O'].Pos); W {---} P$($nv['W'].Pos)"
Check 'E15/a' 'naive 0 stops' (T $naiveTxt) (T 'U1 {---} P1, P1; U2 {---} P2; O {---} P3; W {---} P4') $naiveTxt
# (b) U3: no full stints and no other car of its model -> class-wide stints (rule 5), n_hi unbounded
$classAll = @(26, 27, 28, 29, 30)            # W: 26, 27, 28; O: 29, 30
$aU3 = 10; $hiAll = ($classAll | Measure-Object -Maximum).Maximum; $mdAll = Med $classAll
$nU3 = @((N-Stops $Lrem $hiAll $aU3), (N-Stops $Lrem $mdAll $aU3), [double]::PositiveInfinity)
$clsB = @($cls) + , @{ Name = 'U3'; Ord = 4; G = 65.0; N = $nU3; L = $Lst; Rho = @(0, 0, 0) }
$netB = Get-Net $clsB
$nvB = Get-Net @($cls + , @{ Name = 'U3'; Ord = 4; G = 65.0; N = @(0, 0, 0); L = $Lst; Rho = @(0, 0, 0) })
foreach ($k in $netB.Keys) { $v = $netB[$k]; "E15b $k NT $(Nm $v.Mid) [$(Nm $v.Lo)..$(Nm $v.Hi)] net P$($v.Pos) range $(Pr $v.Best $v.Worst)" }
"E15b naive U3 0 stops: " + (($nvB.Keys | ForEach-Object { "$_ P$($nvB[$_].Pos) $(Pr $nvB[$_].Best $nvB[$_].Worst)" }) -join ', ')
Step 'E15/b' 'class max, median' "{->} {cy:max} $(Nm $hiAll), {cy:med} $(Nm $mdAll)."
Check 'E15/b' 'U3 n_lo' $nU3[0] '1' "n_lo = n($(Nm $hiAll)) = ceil(($Lrem {-} $(Nm ($hiAll - $aU3)))/$(Nm $hiAll)) = $($nU3[0])"
Check 'E15/b' 'U3 n_mid' $nU3[1] '1' "n_mid = n($(Nm $mdAll)) = ceil(($Lrem {-} $(Nm ($mdAll - $aU3)))/$(Nm $mdAll)) = $($nU3[1])"
$v = $netB['U3']
Check 'E15/b' 'U3 NT' "$(Nm $v.Mid) [$(Nm $v.Lo)..$(Nm $v.Hi)]" "125 [122..$INF]" "$($nU3[1]) ({>=} $($nU3[0]))$([char]0x00BB), ``NT = $(Nm $v.Mid) [$(Nm $v.Lo)..$(Nm $v.Hi)]``"
foreach ($n in 'O', 'U1', 'W', 'U3', 'U2') { foreach ($fr in (Range-Frag $netB $n)) { Step 'E15/b' "range $n" $fr } }
Check 'E15/b' 'result' (T (Net-Line $netB @('O', 'U1', 'W', 'U3', 'U2'))) (T 'O {---} P1, P1{--}P2; U1 {---} P2, P1{--}P5; W {---} P3, P2{--}P4; U3 {---} P4, P2{--}P5; U2 {---} P5, P3{--}P5') (Net-Line $netB @('O', 'U1', 'W', 'U3', 'U2'))
$naiveB = "``NT = $(Nm $nvB['U3'].Mid)``): U3 {---} P$($nvB['U3'].Pos), $(Pr $nvB['U3'].Best $nvB['U3'].Worst); O {---} P$($nvB['O'].Pos), $(Pr $nvB['O'].Best $nvB['O'].Worst)"
Check 'E15/b' 'naive U3 0 stops' (T $naiveB) (T '`NT = 65`): U3 {---} P1, P1; O {---} P2, P2{--}P3') $naiveB

# E16: only full stints; short, repair, drive-through and splash do not close a full stint (cases 8, 9, 14)
$Sc = 28.0; $sigC = 1.0
$first4 = @(@{ Lap = 27; Kind = 'Stop'; S = 28.4 }, @{ Lap = 34; Kind = 'Stop'; S = 27.9 }, @{ Lap = 62; Kind = 'Stop'; S = 27.6 }, @{ Lap = 89; Kind = 'Stop'; S = 28.2 })
$later = @(@{ Lap = 105; Kind = 'Stop'; S = 61.0 }, @{ Lap = 108; Kind = 'DriveThrough'; S = 0.0 }, @{ Lap = 111; Kind = 'Stop'; S = 8.0 })
# 4.4 anomaly per stop (rule 6: anomalous stops stay out of the median), full stints (rule 6),
# age range (rule 7), capacity growth (rule 8), short stint widening (rule 10)
function Analyze-Rival($visits, [int]$lapNow, [double]$L) {
  $normalS = @(); $prevLap = 0; $stints = @(); $an = @()
  foreach ($v in $visits) {
    $len = $v.Lap - $prevLap; $prevLap = $v.Lap; $normal = $false
    if ($v.Kind -eq 'Stop') {
      if ($normalS.Count -ge 3) { $m = Med $normalS; $mad = Med ($normalS | ForEach-Object { [math]::Abs($_ - $m) }); $sig = 1.4826 * $mad; $thr = Max2 3.0 (3 * $sig) }
      else { $m = $Sc; $mad = $null; $sig = $sigC; $thr = Max2 5.0 (3 * $sigC) }
      $normal = [math]::Abs($v.S - $m) -le $thr
      $an += [pscustomobject]@{ Lap = $v.Lap; S = $v.S; Med = $m; Mad = $mad; Sig = $sig; Thr = $thr; Dev = [math]::Abs($v.S - $m); Normal = $normal; Own = $normalS.Count }
      if ($normal) { $normalS += $v.S }
    }
    $stints += [pscustomobject]@{ Len = $len; EndsNormal = $normal; Kind = $v.Kind; Lap = $v.Lap }
  }
  $cand = @($stints | Where-Object { $_.EndsNormal } | ForEach-Object { $_.Len }); $half = 0.5 * (Med $cand)
  $full = @($cand | Where-Object { $_ -ge $half }); $short = @($cand | Where-Object { $_ -lt $half })
  $Slo = ($full | Measure-Object -Minimum).Minimum; $Smid = Med $full; $Shi = ($full | Measure-Object -Maximum).Maximum
  $aLo = $lapNow - (@($visits | Where-Object { $_.Kind -eq 'Stop' })[-1]).Lap
  $aHi = $lapNow - (@($stints | Where-Object { $_.EndsNormal })[-1]).Lap
  $plus = if ($short.Count -gt 0) { 1 } else { 0 }
  $nBase = @((N-Stops $L $Shi $aLo), (N-Stops $L $Smid $aHi), (N-Stops $L $Slo $aHi))
  $wBase = @(($lapNow + [math]::Max(0, (Max2 $Slo $aHi) - $aHi)), ($lapNow + [math]::Max(0, (Max2 $Shi $aLo) - $aLo)))
  $all = @($stints | ForEach-Object { $_.Len })
  [pscustomobject]@{ An = $an; Stints = $all; Cand = $cand; Half = $half; Full = $full; Short = $short; Slo = $Slo; Smid = $Smid; Shi = $Shi; aLo = $aLo; aHi = $aHi; L = $L
    NBase = $nBase; N = @($nBase[0], $nBase[1], ($nBase[2] + $plus)); WBase = $wBase; W = @($(if ($plus) { $lapNow } else { $wBase[0] }), $wBase[1]); LapNow = $lapNow }
}
function NFrag($L, $S, $a, $n) { "n($(Nm $S), $(Nm $a)) = ceil(($(Nm $L) {-} $(Nm ((Max2 $S $a) - $a)))/$(Nm (Max2 $S $a))) = $n" }
function Rng($n) { "$($n[1]) ($($n[0]){--}$($n[2]))" }
$ya = Analyze-Rival $first4 100 50
$yb = Analyze-Rival ($first4 + $later) 114 36
foreach ($y in @($ya, $yb)) {
  foreach ($e in $y.An) { "E16 lap $($e.Lap) S $($e.S): own normal $($e.Own) median $(Fx $e.Med 2) threshold $(Fx $e.Thr 2) dev $(Fx $e.Dev 2) -> $(if ($e.Normal) { 'normal' } else { 'ANOMALY' })" }
  "E16 now $($y.LapNow): stints $($y.Stints -join ',') normal-ended $($y.Cand -join ',') half $(Fx $y.Half 1) full $($y.Full -join ',') S $($y.Slo)/$($y.Smid)/$($y.Shi) a $($y.aLo)..$($y.aHi) n $($y.N[1]) ($($y.N[0])-$($y.N[2])) [no rule 10: $($y.NBase[1]) ($($y.NBase[0])-$($y.NBase[2]))] window $($y.W[0])-$($y.W[1]) [no rule 10: $($y.WBase[0])-$($y.WBase[1])]"
}
# the anomaly lines of the common part
$e27 = $ya.An | Where-Object { $_.Lap -eq 27 }; $e89 = $ya.An | Where-Object { $_.Lap -eq 89 }
Step 'E16' 'class threshold' "max(5, 3{.}$(Fx $sigC 1)) = $(Nm $e27.Thr)"
Step 'E16' 'deviations 27, 34, 62' (($ya.An | Where-Object { $_.Lap -lt 89 } | ForEach-Object { Fx $_.Dev 1 }) -join ', ')
Step 'E16' 'lap 89' "``MAD = $(Nm $e89.Mad)``, "
Step 'E16' 'lap 89 threshold' "max(3, $(Fx (3 * $e89.Sig) 2)) = $(Nm $e89.Thr)``; ``|$(Fx $e89.S 1) {-} $(Fx $e89.Med 1)| = $(Fx $e89.Dev 1)"
if (@($ya.An | Where-Object { -not $_.Normal }).Count -ne 0) { $script:fails++; "   [MISMATCH] E16 first visits must all be normal" }
# (a) only the short stint
Step 'E16/a' 'stints' "$($ya.Stints -join ', ') "
Step 'E16/a' 'half median' "$(Fx $ya.Half 1) {->} $($ya.Short -join ', ')"
Step 'E16/a' 'S lo/mid/hi, age' "lo/mid/hi = $($ya.Slo)/$($ya.Smid)/$($ya.Shi); "
Step 'E16/a' 'age' "a = $($ya.LapNow) {-} 89 = $($ya.aHi)"
Step 'E16/a' 'n_lo' ("n_lo = " + (NFrag $ya.L $ya.Shi $ya.aLo $ya.N[0]))
Step 'E16/a' 'n_mid' ("n_mid = " + (NFrag $ya.L $ya.Smid $ya.aHi $ya.N[1]))
Step 'E16/a' 'n_hi' "n_hi = n($(Nm $ya.Slo), $(Nm $ya.aHi)) + 1 = $($ya.N[2])"
Check 'E16/a' 'stops' (T (Rng $ya.N)) (T '2 (2{--}3)') "{->} ``$(Rng $ya.N)``"
Step 'E16/a' 'window 5.2' "[$($ya.LapNow) + $($ya.WBase[0] - $ya.LapNow), $($ya.LapNow) + $($ya.WBase[1] - $ya.LapNow)]"
Check 'E16/a' 'window' (T "$($ya.W[0]){--}$($ya.W[1])") (T '100{--}117') "$($ya.W[0]){--}$($ya.W[1])."
Check 'E16/a' 'short stint dropped only' (T (Rng $ya.NBase)) (T '2 (2{--}2)') "``$(Rng $ya.NBase)``, "
Step 'E16/a' 'dropped-only window' "$($ya.WBase[0]){--}$($ya.WBase[1]) {---}"
$sLoN = ($ya.Cand | Measure-Object -Minimum).Minimum; $sMidN = Med $ya.Cand; $sHiN = ($ya.Cand | Measure-Object -Maximum).Maximum
$nNa = @((N-Stops $ya.L $sHiN $ya.aLo), (N-Stops $ya.L $sMidN $ya.aHi), (N-Stops $ya.L $sLoN $ya.aHi))
Step 'E16/a' 'naive S' "lo/mid/hi = $sLoN/$sMidN/$sHiN"
Step 'E16/a' 'naive growth' "max($sLoN, $($ya.aHi)) = $(Nm (Max2 $sLoN $ya.aHi))"
Step 'E16/a' 'naive n_hi' "n_hi = ceil($(Nm (X-Of $ya.L $sLoN $ya.aHi))/$(Nm (Max2 $sLoN $ya.aHi))) = $($nNa[2])"
Check 'E16/a' 'naive stops' (T (Rng $nNa)) (T '2 (2{--}5)') "``$(Rng $nNa)``"
# (b) all kinds together
$e105 = $yb.An | Where-Object { $_.Lap -eq 105 }; $e111 = $yb.An | Where-Object { $_.Lap -eq 111 }
Step 'E16/b' 'lap 105' "``MAD = $(Nm $e105.Mad)``"
Step 'E16/b' 'lap 105 dev' "|$(Fx $e105.S 1) {-} $(Fx $e105.Med 2)| = $(Fx $e105.Dev 2)"
Step 'E16/b' 'lap 111 dev' "|$(Fx $e111.S 1) {-} $(Fx $e111.Med 2)| = $(Fx $e111.Dev 2)"
if ($e105.Normal -or $e111.Normal) { $script:fails++; "   [MISMATCH] E16 stops 105 and 111 must be anomalies" }
$alt = Med @(28.4, 27.9, 27.6, 28.2, 61.0)
Step 'E16/b' 'lap 111 if 61.0 were in the median' "$(Fx $alt 1)``, "
Check 'E16/b' 'stints' ($yb.Stints -join ', ') '27, 7, 28, 27, 16, 3, 3' ": $($yb.Stints -join ', ')."
Check 'E16/b' 'full stints' ($yb.Full -join ', ') '27, 28, 27' "$($yb.Full -join ', ') {->} ``"
Step 'E16/b' 'S lo/mid/hi' "lo/mid/hi = $($yb.Slo)/$($yb.Smid)/$($yb.Shi)."
Step 'E16/b' 'a_lo' "a_lo = $($yb.LapNow) {-} 111 = $($yb.aLo)"
Step 'E16/b' 'a_hi' "a_hi = $($yb.LapNow) {-} 89 = $($yb.aHi)"
Check 'E16/b' 'age' "$($yb.aLo)..$($yb.aHi)" '3..25' "$($yb.aLo)..$($yb.aHi)``"
Step 'E16/b' 'n_lo' ("n_lo = " + (NFrag $yb.L $yb.Shi $yb.aLo $yb.N[0]))
Step 'E16/b' 'n_mid' ("n_mid = " + (NFrag $yb.L $yb.Smid $yb.aHi $yb.N[1]))
Step 'E16/b' 'n_hi' "n_hi = n($(Nm $yb.Slo), $(Nm $yb.aHi)) + 1 = $($yb.N[2])"
Check 'E16/b' 'stops' (T (Rng $yb.N)) (T '2 (1{--}3)') "{->} ``$(Rng $yb.N)``"
Step 'E16/b' 'window rule 7' "[$($yb.LapNow) + max(0, $($yb.Slo) {-} $($yb.aHi)), $($yb.LapNow) + max(0, $($yb.Shi) {-} $($yb.aLo))]``, "
Step 'E16/b' 'window rule 7 laps' "$($yb.WBase[0]){--}$($yb.WBase[1]); "
Check 'E16/b' 'window' (T "$($yb.W[0]){--}$($yb.W[1])") (T '114{--}139') "$($yb.W[0]){--}$($yb.W[1])."
$allB = $yb.Stints; $sLoA = ($allB | Measure-Object -Minimum).Minimum; $sMidA = Med $allB; $sHiA = ($allB | Measure-Object -Maximum).Maximum
$nAll = @((N-Stops $yb.L $sHiA $yb.aLo), (N-Stops $yb.L $sMidA $yb.aLo), (N-Stops $yb.L $sLoA $yb.aLo))
Step 'E16/b' 'naive S' "= $sLoA/$sMidA/$sHiA "
Step 'E16/b' 'naive n' "``n($sHiA, $($yb.aLo)) = $($nAll[0])``, ``n($sMidA, $($yb.aLo)) = $($nAll[1])``, ``n($sLoA, $($yb.aLo)) = $($nAll[2])``"
Check 'E16/b' 'naive stops' (T (Rng $nAll)) (T '2 (1{--}12)') "``$(Rng $nAll)``;"
$midSplash = N-Stops $yb.L $yb.Smid $yb.aLo
Check 'E16/b' 'splash counted as refuel' $midSplash '1' "``n($($yb.Smid), $($yb.aLo)) = $midSplash`` {---}"

# E17: stint age above the predicted capacity (case 11)
$st = @(26, 27, 30); $a = 28; $lapNow = 120; $L17 = 56
$lo = ($st | Measure-Object -Minimum).Minimum; $mid = Med $st; $hi = ($st | Measure-Object -Maximum).Maximum
$n17 = @((N-Stops $L17 $hi $a), (N-Stops $L17 $mid $a), (N-Stops $L17 $lo $a))
$w17 = @(($lapNow + [math]::Max(0, (Max2 $lo $a) - $a)), ($lapNow + [math]::Max(0, (Max2 $hi $a) - $a)))
function N-NoGrow($L, $S, $a) { [math]::Max(0, [math]::Ceiling(($L - ($S - $a)) / $S)) }
$n17bad = @((N-NoGrow $L17 $hi $a), (N-NoGrow $L17 $mid $a), (N-NoGrow $L17 $lo $a))
"E17 n $($n17[1]) ($($n17[0])-$($n17[2])) window $($w17[0])-$($w17[1]) | without growth n $($n17bad[1]) ($($n17bad[0])-$($n17bad[2])), window without clamp $($lapNow + $lo - $a)-$($lapNow + $hi - $a)"
Step 'E17' 'grown lo' "max($lo, $a) = $(Nm (Max2 $lo $a))"
Step 'E17' 'grown mid' "max($mid, $a) = $(Nm (Max2 $mid $a))"
Step 'E17' 'n_lo' ("n_lo = " + (NFrag $L17 $hi $a $n17[0]))
Step 'E17' 'n_mid' "n($(Nm (Max2 $mid $a)), $a) = ceil($(Nm (X-Of $L17 $mid $a))/$(Nm (Max2 $mid $a))) = $($n17[1])"
Check 'E17' 'stops' (T (Rng $n17)) (T '2 (2{--}2)') "{->} ``$(Rng $n17)``"
Step 'E17' 'window' "[$lapNow + max(0, $(Nm (Max2 $lo $a)) {-} $a), $lapNow + max(0, $hi {-} $a)]"
Check 'E17' 'window' (T "$($w17[0]){--}$($w17[1])") (T '120{--}122') "$($w17[0]){--}$($w17[1]):"
Step 'E17' 'without growth' "``n($mid, $a) = ceil($(Nm ($L17 - ($mid - $a)))/$mid) = $($n17bad[1])``, ``n($lo, $a) = ceil($(Nm ($L17 - ($lo - $a)))/$lo) = $($n17bad[2])``"
Check 'E17' 'without growth' (T (Rng $n17bad)) (T '3 (2{--}3)') "``$(Rng $n17bad)``"
Check 'E17' 'window without clamp' (T "$($lapNow + $lo - $a){--}$($lapNow + $hi - $a)") (T '118{--}122') "$($lapNow + $lo - $a){--}$($lapNow + $hi - $a),"

# E18: partial last lap: the fraction is counted, not rounded (case 13).
# K_fin and n are made consistent (rule 9): run without stops -> n by K_fin -> run with the stops (rule 11) -> same K_fin.
$t18 = 10000.0; $Te18 = $t18 + 3680; $EL18 = 60.0
$cars18 = @(@{ Name = 'L'; P = 62.90; Pace = 100.0; Rho = 0.0; Stops = @{}; S = (Med @(40, 40)); Exit = 60.50 },
            @{ Name = 'Z'; P = 62.70; Pace = 100.0; Rho = 0.0; Stops = @{}; S = (Med @(25, 25)); Exit = 49.95 })
$r0 = Invoke-Finish $cars18 $t18 $Te18
$n18 = @{}; $X18 = @{}; $Kf0 = @{}
foreach ($c in $cars18) {
  $Kf0[$c.Name] = @($r0.Fin | Where-Object { $_.Name -eq $c.Name })[0].Laps
  $D = $Kf0[$c.Name] - $c.P; $a = $c.P - $c.Exit
  $X18[$c.Name] = X-Of $D $c.S $a; $n18[$c.Name] = N-Stops $D $c.S $a
  for ($j = 1; $j -le $n18[$c.Name]; $j++) { $c.Stops[[int][math]::Ceiling($c.Exit + $j * $c.S)] = $EL18 }
}
$r1 = Invoke-Finish $cars18 $t18 $Te18
$z = $cars18[1]; $D18 = $Kf0['Z'] - $z.P; $a18 = $z.P - $z.Exit
$Dt = ($Te18 - $t18) / $z.Pace
$bad1 = N-Stops $Dt $z.S $a18; $bad2 = N-Stops ([math]::Floor($D18)) $z.S $a18; $bad3 = N-Stops $D18 $z.S ([math]::Floor($a18))
"E18 run 0: K $($r0.K) L $(Fin-Of $r0 'L') Z $(Fin-Of $r0 'Z') P_L $(Fx $r0.PT['L'] 2) P_Z $(Fx $r0.PT['Z'] 2) | n: L $($n18['L']) (X $(Fx $X18['L'] 2)), Z $($n18['Z']) (X $(Fx $X18['Z'] 2)) stops at $(($z.Stops.Keys | Sort-Object) -join ',')"
"E18 run 1: K $($r1.K) chk $(Fx $r1.Chk 2) L $(Fin-Of $r1 'L') Z $(Fin-Of $r1 'Z') P_Z $(Fx $r1.PT['Z'] 2) | wrong: D=time/pace $(Fx $Dt 2) -> $bad1; floor(D) -> $bad2; floor(a) -> $bad3"
Step 'E18' 'L line 100' "100@``$(Nm $t18) + ($($r0.K) {-} $(Fx $cars18[0].P 2)){.}$(Nm $cars18[0].Pace) = $(Fx (Cr-At $r0 'L' $r0.K) 2)``"
Check 'E18' 'P_L(T_exp)' (Fx $r0.PT['L'] 2) '99.70' "P_L(T_exp) = $(P-Frag $r0.PA['L'] 2)"
Check 'E18' 'P_Z(T_exp) without stops' (Fx $r0.PT['Z'] 2) '99.50' "P_Z(T_exp) = $(P-Frag $r0.PA['Z'] 2)"
Step 'E18' 'K run 0' "``K = $($r0.K)``"
Check 'E18' 'X of L' (Fx $X18['L'] 2) "$($MN)0.50" "X = $($Kf0['L']) {-} $(Fx $cars18[0].Exit 2) {-} $(Nm $cars18[0].S) = $(Fx $X18['L'] 2)"
Step 'E18' 'n of L' "$(if ($n18['L'] -eq 0) { '' } else { 'NONZERO ' }){->} 0"
Check 'E18' 'distance' (Fx $D18 2) '37.30' "D = $($Kf0['Z']) {-} $(Fx $z.P 2) = $(Fx $D18 2)"
Step 'E18' 'age' "a = $(Fx $z.P 2) {-} $(Fx $z.Exit 2) = $(Fx $a18 2)"
Check 'E18' 'X' (Fx $X18['Z'] 2) '25.05' "X = $(Fx $D18 2) {-} ($(Nm $z.S) {-} $(Fx $a18 2)) = $(Fx $X18['Z'] 2)"
Step 'E18' 'X other form' "$($Kf0['Z']) {-} $(Fx $z.Exit 2) {-} $(Nm $z.S)"
Check 'E18' 'stops' $n18['Z'] '2' "n = ceil($(Fx $X18['Z'] 2)/$(Nm $z.S)) = $($n18['Z'])"
$sl = @($z.Stops.Keys | Sort-Object)
Step 'E18' 'stop laps' "ceil($(Fx $z.Exit 2) + $(Nm $z.S)) = $($sl[0])`` "
Step 'E18' 'stop laps 2' "ceil($(Fx $z.Exit 2) + $(Nm (2 * $z.S))) = $($sl[1])"
Step 'E18' 'Z crossings' "Z: $(Cr-List $r1 'Z' 74 75), {...}, $(Cr-List $r1 'Z' 98 100)."
Check 'E18' 'P_Z(T_exp) with stops' (Fx $r1.PT['Z'] 2) '98.90' "P_Z(T_exp) = $(P-Frag $r1.PA['Z'] 2)"
Check 'E18' 'checkered' (Fin-Of $r1 'L') '100@13710.00' "``K = $($r1.K)``, {cy:chk} {---} L ``$(Fin-Of $r1 'L')``."
Check 'E18' 'Z finish' (Fin-Of $r1 'Z') '100@13850.00' "$(Fx $r1.Chk 2): ``$(Fin-Of $r1 'Z')``"
$zf = @($r1.Fin | Where-Object { $_.Name -eq 'Z' })[0].Laps
$script:checks++; if ($zf -ne $Kf0['Z'] -or $r1.K -ne $r0.K) { $script:fails++; "   [MISMATCH] E18 K_fin not consistent: run0 $($Kf0['Z']) run1 $zf" } else { "   [ok] E18 K_fin consistent: n from K_fin $zf, run with the stops gives $zf" }
Check 'E18' 'wrong D = time/pace: stops' $bad1 '1' "{cy:give} Z $bad1 "
Check 'E18' 'wrong floor(D): stops' $bad2 '1' "{cy:give} Z $bad2 "
Check 'E18' 'wrong floor(a): stops' $bad3 '1' "{cy:give} Z $bad3 "
Step 'E18' 'wrong time/pace X' "= $(Fx $Dt 2) ({cy:lastlap}) {->} ``X = $(Fx (X-Of $Dt $z.S $a18) 2)``"
Step 'E18' 'wrong floor(D)' "``floor(D) = $([math]::Floor($D18))`` {->} ``X = $(Fx (X-Of ([math]::Floor($D18)) $z.S $a18) 2)``"
Step 'E18' 'wrong floor(a)' "``floor(a) = $([math]::Floor($a18))`` {->} ``X = $(Fx (X-Of $D18 $z.S ([math]::Floor($a18))) 2)``"
if ($bad2 -ne 1 -or $bad3 -ne 1) { $script:fails++; "   [MISMATCH] E18 wrong readings must give 1 stop" }

# E19: own partial refuel -> shorter next stint, by the FuelTracker formulas of 07 section 5.1 (case 10)
$Cuse = 85.0 * 1.0; $b = 3.10; $mrg = 1; $F = 5.0 + 40.0; $L19 = 50
$need = ($L19 + $mrg) * $b
$nOwn = [math]::Max(0, [math]::Ceiling(($need - $F) / $Cuse)); $nFull = [math]::Max(0, [math]::Ceiling(($need - $Cuse) / $Cuse))
"E19 laps on fuel $(Fx ($F / $b) 2) (full tank $(Fx ($Cuse / $b) 2))  n_own $nOwn (if a full tank were assumed: $nFull)"
Check 'E19' 'laps on fuel' (Fx ($F / $b) 2) '14.52' "$(Fx $F 1)/$(Fx $b 2) = $(Fx ($F / $b) 2)"
Step 'E19' 'full tank laps' "$(Nm $Cuse)/$(Fx $b 2) = $(Fx ($Cuse / $b) 2)"
Check 'E19' 'stops' $nOwn '2' "ceil(($($L19 + $mrg){.}$(Fx $b 2) {-} $(Fx $F 1))/$(Nm $Cuse)) = ceil($(Fx ($need - $F) 1)/$(Nm $Cuse)) = $nOwn"
Check 'E19' 'stops if full tank assumed' $nFull '1' "ceil(($(Fx $need 1) {-} $(Nm $Cuse))/$(Nm $Cuse)) = $nFull"

if ($script:fails -gt 0) { "E10+ : $($script:fails) of $($script:checks) checks MISMATCH"; exit 1 } else { "E10+ : all $($script:checks) checks match 07 section 13" }
