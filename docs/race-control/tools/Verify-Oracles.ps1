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
# E10 and later: edge cases of 07 section 13 (E10-E19: task MATH-06; rules 3, 4, 5, 7, 10, 11 as decided by
# the user on 2026-12-06 and E20-E24: task MATH-07; the time line, the E22 stop laps and E24: MATH-07-f1).
# Recomputed from the INPUTS of each example with generic helpers below; no intermediate number is copied
# from the text. Rule 3 is computed twice, as written by the user ("the race leader at the moment of the
# crossing") and as "first completion of lap K"; the two must agree in every run. Each check rebuilds, from the script's own numbers, the exact expression written in 07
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
                  @('their', '%u0418%u0445 62-%u0435 %u043f%u0435%u0440%u0435%u0441%u0435%u0447%u0435%u043d%u0438%u044f'), @('lastlap', '%u043f%u043e%u0441%u043b%u0435%u0434%u043d%u0438%u0439 %u043a%u0440%u0443%u0433 %u043d%u0435 %u0434%u043e%u0435%u0437%u0436%u0430%u0435%u0442%u0441%u044f'), @('max', '%u043c%u0430%u043a%u0441%u0438%u043c%u0443%u043c'), @('med', '%u043c%u0435%u0434%u0438%u0430%u043d%u0430'), @('give', '%u0434%u0430%u044e%u0442'), @('plays', '%u0444%u0438%u043d%u0438%u0448%u0438%u0440%u0443%u0435%u0442'),
                  @('less', '%u043c%u0435%u043d%u044c%u0448%u0435'), @('notmore', '%u043d%u0435 %u0431%u043e%u043b%u044c%u0448%u0435'), @('notless', '%u043d%u0435 %u043c%u0435%u043d%u044c%u0448%u0435'),
                  @('already', '%u0443%u0436%u0435 %u0431%u043e%u043b%u044c%u0448%u0435'), @('was', '%u0431%u044b%u043b%u043e'), @('became', '%u0441%u0442%u0430%u043b%u043e'), @('diff', '%u0420%u0430%u0437%u043d%u0438%u0446%u0430'))) { $CY[$kv[0]] = [regex]::Unescape($kv[1].Replace('%u', '\u')) }
# MATH-07-f1: words of the time-line steps (E22, E24): on, rest, "lap of", window, centre, laps
foreach ($kv in @(@('on', '%u043d%u0430'), @('rest', '%u043e%u0441%u0442%u0430%u0442%u043e%u043a'), @('lapof', '%u043a%u0440%u0443%u0433 %u0438%u0437'),
                  @('win', '%u043e%u043a%u043d%u043e'), @('centre', '%u0446%u0435%u043d%u0442%u0440'), @('laps', '%u043a%u0440%u0443%u0433%u0438'))) { $CY[$kv[0]] = [regex]::Unescape($kv[1].Replace('%u', '\u')) }
$LQ = [string][char]0x00AB; $RQ = [string][char]0x00BB   # guillemets
$APX = [string][char]0x2248; $SHAT = [string][char]0x015C; $DLT = [string][char]0x0394; $TAU = [string][char]0x03C4; $SDL = [string][char]0x03B4   # approx, S-hat, Delta, tau, delta
function T([string]$s) { $s = [regex]::Replace($s, '\{cy:([a-z]+)\}', { param($m) $CY[$m.Groups[1].Value] }); $s.Replace('{<<}', $LQ).Replace('{>>}', $RQ).Replace('{-}', $MN).Replace('{.}', $DOT).Replace('{---}', $MD).Replace('{--}', $ND).Replace('{>=}', $GE).Replace('{->}', $AR).Replace('{inf}', $INF).Replace('{...}', $ELL3).Replace('{~}', $APX).Replace('{S^}', $SHAT).Replace('{D}', $DLT).Replace('{tau}', $TAU).Replace('{dl}', $SDL) }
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
# a property computed by the script alone (no text fragment)
function Assert($id, $what, $cond) {
  $script:checks++
  if ($cond) { "   [ok] $id $what" } else { $script:fails++; "   [MISMATCH] $id $what" }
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
# the same with the time printed with 2 decimals: "72 + (7232.30 - 7145.00)/100 = 72.8730"
function P-FragAt($pa, [int]$d) {
  if ($pa.FromState) { P-Frag $pa $d }
  else { "$($pa.K0) + ($(Fx $pa.At 2) {-} $(Fx $pa.T0 2))/$(Nm ($pa.T1 - $pa.T0)) = $(Fx $pa.P $d)" }
}
# rule 3 as the user wrote it: crossings at or after T_exp made by the car that leads the race (all classes)
# at that moment by predicted progress. Returns the first two (checkered; with "+1 lap": white flag, checkered).
function Get-LeaderCrossings($cars, $cr, [double]$t0, [double]$Texp) {
  $all = @(foreach ($c in $cars) { foreach ($x in $cr[$c.Name]) { if ($x[1] -ge $Texp) { [pscustomobject]@{ Name = $c.Name; K = $x[0]; T = $x[1] } } } })
  $out = @()
  foreach ($e in @($all | Sort-Object T)) {
    $lead = $true
    foreach ($c in $cars) {
      if ($c.Name -eq $e.Name) { continue }
      $p = Get-ProgressAt $c $cr[$c.Name] $t0 $e.T
      if ($null -eq $p -or $p.P -ge $e.K) { $lead = $false }
    }
    if ($lead) { $out += $e; if ($out.Count -ge 2) { break } }
  }
  , $out
}
# timed race finish (07 sections 8.1/8.2 with rule 3). WRONG rules for the examples:
# $FixedLeader = name -> "leader fixed in advance"; -AnyCar -> "the first crossing of any car after 0 ends the race";
# -WhiteFlagNext -> "+1 lap: checkered at the next crossing of the car that took the white flag"
function Invoke-Finish($cars, [double]$t0, [double]$Texp, [switch]$ExtraLap, [string]$FixedLeader, [switch]$AnyCar, [switch]$WhiteFlagNext) {
  $cr = @{}; $pT = @{}; $pa = @{}
  foreach ($c in $cars) { $cr[$c.Name] = Get-Crossings $c $t0 ($Texp + 1000); $pa[$c.Name] = Get-ProgressAt $c $cr[$c.Name] $t0 $Texp; $pT[$c.Name] = $pa[$c.Name].P }
  $equiv = $null
  if ($FixedLeader) {
    $first = @($cr[$FixedLeader] | Where-Object { $_[1] -ge $Texp })[0]
    $chk = $first[1]; $K = $first[0]
  } elseif ($AnyCar) {
    $chk = (@($cars | ForEach-Object { @($cr[$_.Name] | Where-Object { $_[1] -ge $Texp }) } | ForEach-Object { $_[1] }) | Measure-Object -Minimum).Minimum
    $K = $null
  } else {
    $K = [math]::Ceiling(($pT.Values | Measure-Object -Maximum).Maximum)
    if ($ExtraLap) { $K++ }
    $firstK = @(@($cars | ForEach-Object { $n = $_.Name; @($cr[$n] | Where-Object { $_[0] -eq $K }) | ForEach-Object { [pscustomobject]@{ Name = $n; T = $_[1] } } }) | Sort-Object T)[0]
    $chk = $firstK.T
    $lc = Get-LeaderCrossings $cars $cr $t0 $Texp
    $lead = if ($ExtraLap) { $lc[1] } else { $lc[0] }
    $equiv = ($null -ne $lead -and $lead.T -eq $chk -and $lead.Name -eq $firstK.Name -and $lead.K -eq $K)
    if ($WhiteFlagNext) {
      $K0 = $K - 1; $wf = @(@($cars | ForEach-Object { $n = $_.Name; @($cr[$n] | Where-Object { $_[0] -eq $K0 }) | ForEach-Object { [pscustomobject]@{ Name = $n; T = $_[1] } } }) | Sort-Object T)[0]
      $chk = @($cr[$wf.Name] | Where-Object { $_[1] -gt $wf.T })[0][1]; $equiv = $null
    }
  }
  $fin = foreach ($c in $cars) {
    $f = @($cr[$c.Name] | Where-Object { $_[1] -ge $chk })[0]
    $lastLap = if ($c.ContainsKey('LastLap')) { $c.LastLap } else { [math]::Floor($c.P) }
    $lastT = if ($c.ContainsKey('LastTime')) { $c.LastTime } else { $t0 - ($c.P - [math]::Floor($c.P)) * $c.Pace }
    [pscustomobject]@{ Name = $c.Name; Laps = $f[0]; Time = $f[1]; LastLap = $lastLap; LastTime = $lastT }
  }
  # rule 4: (laps desc, finish time asc), tie -> last line crossing at t (more laps, then earlier)
  $ord = @($fin | Sort-Object @{ e = { $_.Laps }; Descending = $true }, @{ e = { [math]::Round($_.Time, 3) } }, @{ e = { $_.LastLap }; Descending = $true }, @{ e = { $_.LastTime } })
  $byName = @{}; foreach ($c in $cars) { $byName[$c.Name] = $c }
  [pscustomobject]@{ K = $K; Chk = $chk; Order = ($ord.Name -join ', '); Fin = $ord; PT = $pT; PA = $pa; Cr = $cr; Equiv = $equiv; Cars = $byName; T0 = $t0 }
}
# rule 3: "first completion of K" and "the race leader at the moment of the crossing" must give the same checkered
function Equiv($id, $r) {
  $script:checks++
  if ($r.Equiv) { "   [ok] $id rule 3: first completion of lap $($r.K) = crossing of the race leader at that moment ($(Fx $r.Chk 2))" }
  else { $script:fails++; "   [MISMATCH] $id rule 3: first completion of lap K differs from the leader-at-the-crossing rule" }
}
# progress of a car at time T in a finished run
function P-In($r, $name, [double]$T) { Get-ProgressAt $r.Cars[$name] $r.Cr[$name] $r.T0 $T }
# rule 4 ("practically equal"): rows in display order; a chain of neighbours with &$same -> each gets all positions of the group
$EPS = 1.0
function Approx-Groups($rows, [scriptblock]$same) {
  $pos = @{}; $n = @($rows).Count; $i = 0
  while ($i -lt $n) {
    $j = $i
    while ($j + 1 -lt $n -and (& $same $rows[$j] $rows[$j + 1])) { $j++ }
    for ($k = $i; $k -le $j; $k++) { $pos[$rows[$k].Name] = @(($i + 1)..($j + 1)) }
    $i = $j + 1
  }
  $pos
}
function Fin-Approx($r) { Approx-Groups @($r.Fin) { param($a, $b) $a.Laps -eq $b.Laps -and [math]::Abs($a.Time - $b.Time) -lt $EPS } }
# net position ranges of 07 section 7 widened by rule 4
function Net-Approx($net) {
  $rows = @($net.Keys | ForEach-Object { [pscustomobject]@{ Name = $_; Mid = $net[$_].Mid } })
  $g = Approx-Groups $rows { param($a, $b) -not [double]::IsInfinity($b.Mid) -and [math]::Abs($a.Mid - $b.Mid) -lt $EPS }
  $res = [ordered]@{}
  foreach ($k in $net.Keys) {
    $v = $net[$k]; $p = $g[$k]
    $res[$k] = [pscustomobject]@{ Pos = $v.Pos; Best = [math]::Min($v.Best, ($p | Measure-Object -Minimum).Minimum); Worst = [math]::Max($v.Worst, ($p | Measure-Object -Maximum).Maximum); Mid = $v.Mid; Lo = $v.Lo; Hi = $v.Hi; Gap = $v.Gap }
  }
  $res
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
Equiv 'E11' $r
$pl = P-In $r 'A' $r.Chk
Check 'E11' 'A behind B at the checkered (user rule 3)' (Fx $pl.P 4) '72.8730' "``P_A = $(P-FragAt $pl 4)`` {cy:less} $($r.K)"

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
Equiv 'E12/a' $r; Equiv 'E12/a +1 lap' $x
$pl = P-In $r 'A' $r.Chk
Check 'E12/a' 'A behind B at the checkered (user rule 3)' (Fx $pl.P 4) '72.5160' "``P_A = $(P-FragAt $pl 4)`` {cy:less} $($r.K)"
function Laps-Of($r, $name) { @($r.Fin | Where-Object { $_.Name -eq $name })[0].Laps }
$rngTxt = "B {---} $(Laps-Of $r 'B'){--}$(Laps-Of $x 'B') "
Check 'E12/a' 'distance range B' (T $rngTxt) (T 'B {---} 73{--}74 ') $rngTxt
Check 'E12/a' 'distance range A' (T "A {---} $(Laps-Of $r 'A'){--}$(Laps-Of $x 'A');") (T 'A {---} 73{--}74;') "A {---} $(Laps-Of $r 'A'){--}$(Laps-Of $x 'A');"
$script:checks++; if ($r.Order -ne $x.Order) { $script:fails++; "   [MISMATCH] E12/a order differs between K and K+1" } else { "   [ok] E12/a order $($r.Order) under both rules" }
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
Equiv 'E12/b' $r
$pl = P-In $r 'A' $r.Chk
Check 'E12/b' 'A behind B at the checkered (user rule 3)' (Fx $pl.P 4) '72.9429' "``P_A = $(P-FragAt $pl 4)`` {cy:less} $($r.K)"
# consistency: the rule 3 reproduces E5 (A, C, B; checkered 36 laps at 3660)
$e5 = Invoke-Finish @(@{ Name = 'A'; P = 33.40; Pace = 100.0; Rho = 0.0; Stops = @{} }, @{ Name = 'B'; P = 33.10; Pace = 99.0; Rho = 0.0; Stops = @{ 36 = 55.0 } }, @{ Name = 'C'; P = 32.95; Pace = 101.0; Rho = 0.0; Stops = @{} }) 3400 3600
"E5 under rule 3: K $($e5.K) chk $(Fx $e5.Chk 2) order $($e5.Order) (must equal E5: 36, 3660.00, A, C, B)"
$script:checks++; if ($e5.K -ne 36 -or $e5.Order -ne 'A, C, B') { $script:fails++; "   [MISMATCH] E5 under rule 3" }
Equiv 'E5' $e5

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
foreach ($k in $runs.Keys) { Equiv "E13 $k" $runs[$k] }
# rule 4 (user decision): practically equal results -> overlapping ranges; here the ranges do not change
$apxRuns = @(); $notApx = @(); $posApx = @{}; foreach ($b in $base) { $posApx[$b.Name] = @() }
foreach ($k in $runs.Keys) {
  $d = [math]::Abs((Cr-At $runs[$k] 'C' $K13) - (Cr-At $runs[$k] 'D' $K13))
  if ($d -lt $EPS) { $apxRuns += $k; $dApx = $d } else { $notApx += $k; $dNot = $d }
  $g = Fin-Approx $runs[$k]; foreach ($n in $g.Keys) { $posApx[$n] += $g[$n] }
}
Assert 'E13' "rule 4: C and D practically equal in: $($apxRuns -join ', ') (07: central, A better, A worse)" (($apxRuns -join ', ') -eq 'central, A better, A worse')
Step 'E13' 'practically equal' "(``|{D}{tau}| = $(Fx $dApx 2) < 1.0``)"
Step 'E13' 'not practically equal elsewhere' "(``|{D}{tau}| = $(Fx $dNot 2)``)"
$r13a = foreach ($n in 'A', 'C', 'D') { $m = $posApx[$n] | Measure-Object -Minimum -Maximum; "$n {---} $(Pr $m.Minimum $m.Maximum)" }
Assert 'E13' "ranges with rule 4: $(T ($r13a -join '; ')) (unchanged)" ((T ($r13a -join '; ')) -eq (T "A {---} P1; C {---} P2{--}P3; D {---} P2{--}P3"))
Step 'E13' 'ranges with rule 4' "C {---} $(($r13a[1] -split ' ')[-1]), D {---} $(($r13a[2] -split ' ')[-1]), {<<}{~}{>>}"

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
$na = Net-Approx $net
Step 'E14' 'rule 4 J, H' "``|$(Nm $net['J'].Mid) {-} $(Nm $net['H'].Mid)| = $(Nm ([math]::Abs($net['J'].Mid - $net['H'].Mid))) < 1.0``"
Check 'E14' 'result with rule 4' (T (Net-Line $na @('F', 'J', 'H'))) (T 'F {---} P1, P1; J {---} P2, P2{--}P3; H {---} P3, P2{--}P3') (Net-Line $na @('F', 'J', 'H'))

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
# rule 5 (user decision): central forecast, best physically possible scenario, pessimistic bound
$v = $netB['U3']
Assert 'E15/b' "U3 central / best / worst = P$($v.Pos)/P$($v.Best)/P$($v.Worst) (07: P4/P2/P5)" ("P$($v.Pos)/P$($v.Best)/P$($v.Worst)" -eq 'P4/P2/P5')
Step 'E15/b' 'U3 central' "P$($v.Pos) {---} "
Step 'E15/b' 'U3 best physically possible' "P$($v.Best) {---} "
Step 'E15/b' 'U3 pessimistic bound' "P$($v.Worst) {---} "
Assert 'E15/b' "central forecast of U3 (P$($v.Pos)) is not the last place (P$($v.Worst))" ($v.Pos -ne $v.Worst)
# wrong: last place as the central forecast (U3 mid = infinity)
$lastB = Get-Net @($cls + , @{ Name = 'U3'; Ord = 4; G = 65.0; N = @($nU3[0], [double]::PositiveInfinity, [double]::PositiveInfinity); L = $Lst; Rho = @(0, 0, 0) })
Assert 'E15/b' "wrong: last place as central -> U3 P$($lastB['U3'].Pos), U2 P$($lastB['U2'].Pos) (07: U3 P5, U2 P4)" ($lastB['U3'].Pos -eq 5 -and $lastB['U2'].Pos -eq 4)
Step 'E15/b' 'wrong: last place as central' "U3 {---} P$($lastB['U3'].Pos), U2 {---} P$($lastB['U2'].Pos) "
# wrong: U3 excluded from the class (= the class of (a))
Step 'E15/b' 'wrong: excluded W' "W {---} $(Pr $net['W'].Best $net['W'].Worst) "
Step 'E15/b' 'wrong: excluded U1' "U1 {---} $(Pr $net['U1'].Best $net['U1'].Worst) "
Check 'E15/b' 'wrong: excluded U2' (T "U2 {---} P$($net['U2'].Pos), $(Pr $net['U2'].Best $net['U2'].Worst).") (T 'U2 {---} P4, P3{--}P4.') "U2 {---} P$($net['U2'].Pos), $(Pr $net['U2'].Best $net['U2'].Worst)."
# invariant: any known strategy n of U3 in [n_lo, inf) gives ranges of the others inside those with U3 unknown
$bad = 0
foreach ($nk in 1..5) {
  $nk3 = Get-Net @($cls + , @{ Name = 'U3'; Ord = 4; G = 65.0; N = @($nk, $nk, $nk); L = $Lst; Rho = @(0, 0, 0) })
  foreach ($o in 'O', 'U1', 'W', 'U2') {
    if ($netB[$o].Best -gt $nk3[$o].Best -or $netB[$o].Worst -lt $nk3[$o].Worst) { $bad++ }
    if ($nk -eq $nU3[1] -and $netB[$o].Pos -ne $nk3[$o].Pos) { $bad++ }
  }
}
Assert 'E15/b' "invariant: ranges of the others with U3 unknown contain those with U3 known, n = 1..5 ($bad violations)" ($bad -eq 0)
Step 'E15/b' 'invariant range of n' "``n`` = 1{...}5"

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
  $sr0 = Stops-Range $Slo $Smid $Shi $aLo $aHi $L $lapNow 0; $sr1 = Stops-Range $Slo $Smid $Shi $aLo $aHi $L $lapNow $plus
  $all = @($stints | ForEach-Object { $_.Len })
  # user decision on rule 10: the short stint widens only n_hi; the window is not moved (WOld = the former rule 10)
  [pscustomobject]@{ An = $an; Stints = $all; Cand = $cand; Half = $half; Full = $full; Short = $short; Slo = $Slo; Smid = $Smid; Shi = $Shi; aLo = $aLo; aHi = $aHi; L = $L
    NBase = $sr0.N; N = $sr1.N; W = $sr1.W; WOld = @($(if ($plus) { $lapNow } else { $sr1.W[0] }), $sr1.W[1]); LapNow = $lapNow }
}
# 07 section 5.2 with rules 7, 8, 10, 11(c): capacities lo/mid/hi of the representative stints, ages a_lo (proven:
# no stop since) and a_hi (since the last normal Stop: no refuel), distance L, n_hi + $plus (rule 10)
function Stops-Range([double]$Slo, [double]$Smid, [double]$Shi, [double]$aLo, [double]$aHi, [double]$L, [int]$lapNow, [int]$plus, [switch]$NoWiden) {
  $lo = Max2 $Slo $aLo; $md = Max2 $Smid $aLo; $hi = Max2 $Shi $aLo            # rule 8, by the proven age only (rule 7)
  if (-not $NoWiden -and $aLo -gt $Smid) { $hi = Max2 $hi ($aLo + ($aLo - $Smid)) }   # rule 11(c): longer than the median
  # rule 7: no negative fuel -> effective age at most the capacity of the scenario
  $n = @((N-Stops $L $hi $aLo), (N-Stops $L $md ([math]::Min($aHi, $md))), ((N-Stops $L $lo ([math]::Min($aHi, $lo))) + $plus))
  $w = @(($lapNow + [math]::Max(0, $lo - $aHi)), ($lapNow + [math]::Max(0, $hi - $aLo)))
  [pscustomobject]@{ N = $n; W = $w; Lo = $lo; Mid = $md; Hi = $hi }
}
function NFrag($L, $S, $a, $n) { "n($(Nm $S), $(Nm $a)) = ceil(($(Nm $L) {-} $(Nm ((Max2 $S $a) - $a)))/$(Nm (Max2 $S $a))) = $n" }
function Rng($n) { "$($n[1]) ($($n[0]){--}$($n[2]))" }
$ya = Analyze-Rival $first4 100 50
$yb = Analyze-Rival ($first4 + $later) 114 36
foreach ($y in @($ya, $yb)) {
  foreach ($e in $y.An) { "E16 lap $($e.Lap) S $($e.S): own normal $($e.Own) median $(Fx $e.Med 2) threshold $(Fx $e.Thr 2) dev $(Fx $e.Dev 2) -> $(if ($e.Normal) { 'normal' } else { 'ANOMALY' })" }
  "E16 now $($y.LapNow): stints $($y.Stints -join ',') normal-ended $($y.Cand -join ',') half $(Fx $y.Half 1) full $($y.Full -join ',') S $($y.Slo)/$($y.Smid)/$($y.Shi) a $($y.aLo)..$($y.aHi) n $($y.N[1]) ($($y.N[0])-$($y.N[2])) [no rule 10: $($y.NBase[1]) ($($y.NBase[0])-$($y.NBase[2]))] window $($y.W[0])-$($y.W[1]) [former rule 10: $($y.WOld[0])-$($y.WOld[1])]"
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
Step 'E16/a' 'window 5.2' "[$($ya.LapNow) + $($ya.W[0] - $ya.LapNow), $($ya.LapNow) + $($ya.W[1] - $ya.LapNow)]"
Check 'E16/a' 'window (user decision on rule 10)' (T "$($ya.W[0]){--}$($ya.W[1])") (T '116{--}117') "$($ya.W[0]){--}$($ya.W[1]):"
Assert 'E16/a' "no data to start the window now: age $($ya.aHi) < S_lo $($ya.Slo)" ($ya.aHi -lt $ya.Slo)
Step 'E16/a' 'age below S_lo' "$($ya.aHi) {cy:less} ``{S^}_lo = $($ya.Slo)``"
Step 'E16/a' 'changed: was' "{cy:was} $($ya.WOld[0]){--}$($ya.WOld[1]) ("
Step 'E16/a' 'changed: became' "{->} {cy:became} $($ya.W[0]){--}$($ya.W[1])."
Check 'E16/a' 'short stint dropped only' (T (Rng $ya.NBase)) (T '2 (2{--}2)') "``$(Rng $ya.NBase)`` {---} "
$nPlusMid = @($ya.NBase[0], ($ya.NBase[1] + 1), ($ya.NBase[2] + 1))
Check 'E16/a' 'wrong: +1 also to the centre' (T (Rng $nPlusMid)) (T '3 (2{--}3)') "``$(Rng $nPlusMid)``."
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
Check 'E16/b' 'window (user decision on rule 10)' (T "$($yb.W[0]){--}$($yb.W[1])") (T '116{--}139') "$($yb.W[0]){--}$($yb.W[1])."
Step 'E16/b' 'changed: was' "{cy:was} $($yb.WOld[0]){--}$($yb.WOld[1]) ("
Step 'E16/b' 'changed: became' "{->} {cy:became} $($yb.W[0]){--}$($yb.W[1])."
Assert 'E16/b' "rule 7: a_hi $($yb.aHi) <= S_lo $($yb.Slo), no refuel is physically possible" ($yb.aHi -le $yb.Slo)
Step 'E16/b' 'rule 7 clamp not active' "``a_hi = $($yb.aHi)`` {cy:notmore} ``{S^}_lo = $($yb.Slo)``"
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
# user decisions on rules 10, 11: widening above the median does not change E17; the window start "now" is backed by data
$sr17 = Stops-Range $lo $mid $hi $a $a $L17 $lapNow 0
Step 'E17' 'rule 11(c) widening' "``{S^}_hi = max($hi, $a + ($a {-} $mid)) = $(Nm $sr17.Hi)``"
Assert 'E17' "Stops-Range (rules 7, 8, 11c) = $(Rng $sr17.N), window $($sr17.W[0])-$($sr17.W[1]) equals the E17 numbers" ((Rng $sr17.N) -eq (Rng $n17) -and $sr17.W[0] -eq $w17[0] -and $sr17.W[1] -eq $w17[1])
Assert 'E17' "window starts now with data: a $a >= S_lo $lo" ($a -ge $lo)
Step 'E17' 'window start backed by data' "``a = $a`` {cy:notless} ``{S^}_lo = $lo``"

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
Step 'E18' 'rule 11(i): not before the next crossing' "``max($([math]::Floor($z.P) + 1), $($sl[0])) = $([math]::Max([math]::Floor($z.P) + 1, $sl[0]))``"
Equiv 'E18 run 0' $r0; Equiv 'E18 run 1' $r1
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

# E20: rule 3 as decided by the user: the race leader at the moment of the crossing; a lapped car after 0
# does not end the race; "+1 lap" with a leader change on the extra lap; distance range K..K+1 (cases 3, 4, 12)
$cA = @{ Name = 'A'; P = 80.50; Pace = 100.0; Rho = 0.0; Stops = @{ 83 = 60.0 } }
$cB = @{ Name = 'B'; P = 80.30; Pace = 100.0; Rho = 0.0; Stops = @{} }
$cC = @{ Name = 'C'; P = 76.05; Pace = 110.0; Rho = 0.0; Stops = @{} }
$c20 = @($cA, $cB, $cC)
$r = Invoke-Finish $c20 8000 8100
$x = Invoke-Finish $c20 8000 8100 -ExtraLap
$wAny = Invoke-Finish $c20 8000 8100 -AnyCar
$wWhite = Invoke-Finish $c20 8000 8100 -ExtraLap -WhiteFlagNext
"E20 P(T_exp): A $(Fx $r.PT['A'] 4) B $(Fx $r.PT['B'] 4) C $(Fx $r.PT['C'] 4)  K $($r.K) chk $(Fx $r.Chk 2) order $($r.Order)  | +1 lap: chk $(Fx $x.Chk 2) order $($x.Order)  | wrong any car: chk $(Fx $wAny.Chk 2) C $(Fin-Of $wAny 'C')  | wrong white-flag car: chk $(Fx $wWhite.Chk 2) B $(Fin-Of $wWhite 'B')"
Equiv 'E20' $r; Equiv 'E20 +1 lap' $x
Step 'E20' 'crossings' "A {---} $(First-Frag $cA $r 8000), $(Cr-List $r 'A' 82 83); B {---} $(First-Frag $cB $r 8000), $(Cr-List $r 'B' 82 84); C {---} $(First-Frag $cC $r 8000), $(Cr-List $r 'C' 78 79)."
Check 'E20' 'P_A(T_exp)' (Fx $r.PT['A'] 4) '81.5000' "P_A = $(P-Frag $r.PA['A'] 4)"
Check 'E20' 'P_B(T_exp)' (Fx $r.PT['B'] 4) '81.3000' "P_B = $(P-Frag $r.PA['B'] 4)"
Check 'E20' 'P_C(T_exp)' (Fx $r.PT['C'] 4) '76.9591' "P_C = $(P-Frag $r.PA['C'] 4)"
Check 'E20' 'K' $r.K '82' "``K = ceil($(Fx (($r.PT.Values | Measure-Object -Maximum).Maximum) 4)) = $($r.K)``"
Check 'E20' 'checkered' (Fx $r.Chk 2) '8150.00' "A {cy:in} $(Fx $r.Chk 2)."
$pl = P-In $r 'B' $r.Chk
Check 'E20' 'B behind A at the checkered' (Fx $pl.P 4) '81.8000' "``P_B = $(P-FragAt $pl 4)`` {cy:less} $($r.K)"
Assert 'E20' "central order $($r.Order) (07: A, B, C)" ($r.Order -eq 'A, B, C')
Check 'E20' 'C finish' (Fin-Of $r 'C') '78@8214.50' "A {---} ``$(Fin-Of $r 'A')``, B {---} ``$(Fin-Of $r 'B')``, C {---} ``$(Fin-Of $r 'C')``"
$firstAfter = @(@($c20 | ForEach-Object { $n = $_.Name; @($r.Cr[$n] | Where-Object { $_[1] -ge 8100 }) | ForEach-Object { [pscustomobject]@{ Name = $n; K = $_[0]; T = $_[1] } } }) | Sort-Object T)[0]
$pl = P-In $r 'A' $firstAfter.T
Assert 'E20' "the first crossing after 0 is C ($($firstAfter.Name) $($firstAfter.K)@$(Fx $firstAfter.T 2)) and C is not the leader ($($firstAfter.K) < $(Fx $pl.P 4))" ($firstAfter.Name -eq 'C' -and $firstAfter.K -lt $pl.P)
Check 'E20' 'A at the crossing of C' (Fx $pl.P 4) '81.5450' "$($firstAfter.K) {cy:less} ``P_A = $(P-FragAt $pl 4)``"
Check 'E20' 'wrong: any car ends the race' (Fin-Of $wAny 'C') '77@8104.50' "{cy:chk} {cy:in} $(Fx $wAny.Chk 2), C {cy:plays} ``$(Fin-Of $wAny 'C')``"
Step 'E20' '+1 lap K' "``K + 1 = $($x.K)``"
Check 'E20' '+1 lap checkered' (Fx $x.Chk 2) '8270.00' "B {cy:in} $(Fx $x.Chk 2),"
$pl = P-In $x 'A' $x.Chk
Check 'E20' '+1 lap: A behind B at the checkered' (Fx $pl.P 4) '82.7500' "``P_A = $(P-FragAt $pl 4)`` {cy:less} $($x.K)"
Assert 'E20' "+1 lap order $($x.Order) (07: B, A, C)" ($x.Order -eq 'B, A, C')
Check 'E20' '+1 lap A finish' (Fin-Of $x 'A') '83@8310.00' "B {---} ``$(Fin-Of $x 'B')``, A {---} ``$(Fin-Of $x 'A')``, C {---} ``$(Fin-Of $x 'C')``"
Check 'E20' 'wrong: white-flag car takes the checkered' (Fin-Of $wWhite 'B') '84@8370.00' "{cy:chk} {cy:in} $(Fx $wWhite.Chk 2), B {cy:plays} ``$(Fin-Of $wWhite 'B')``"
function Fin-T($r, $name) { @($r.Fin | Where-Object { $_.Name -eq $name })[0].Time }
$rng20 = "A {---} $(Laps-Of $r 'A'){--}$(Laps-Of $x 'A') "
Step 'E20' 'distance range A' $rng20
$rng20b = ", $(Fx (Fin-T $r 'A') 2){--}$(Fx (Fin-T $x 'A') 2); B {---} $(Laps-Of $r 'B'){--}$(Laps-Of $x 'B'), $(Fx (Fin-T $r 'B') 2){--}$(Fx (Fin-T $x 'B') 2); C {---} $(Laps-Of $r 'C'){--}$(Laps-Of $x 'C')."
Check 'E20' 'distance range' (T $rng20b) (T ', 8150.00{--}8310.00; B {---} 82{--}83, 8170.00{--}8270.00; C {---} 78{--}79.') $rng20b
$env20 = foreach ($n in 'A', 'B', 'C') {
  $p1 = [array]::IndexOf(@($r.Order -split ', '), $n) + 1; $p2 = [array]::IndexOf(@($x.Order -split ', '), $n) + 1
  "$n {---} $(Pr ([math]::Min($p1, $p2)) ([math]::Max($p1, $p2)))"
}
Check 'E20' 'position envelope' (T ($env20 -join ', ')) (T 'A {---} P1{--}P2, B {---} P1{--}P2, C {---} P3') "$($env20 -join ', ')."

# E21: rule 4 as decided by the user: practically equal results -> overlapping ranges, not a "winner" (cases 5, 6)
$c21 = @(@{ Name = 'C1'; Ord = 1; G = 0.0; N = @(0, 0, 0); L = $Lst; Rho = @(0, 0, 0) },
         @{ Name = 'C2'; Ord = 2; G = 0.4; N = @(0, 0, 0); L = $Lst; Rho = @(0, 0, 0) },
         @{ Name = 'C3'; Ord = 3; G = 14.0; N = @(0, 0, 0); L = $Lst; Rho = @(0, 0, 0) })
$n21 = Get-Net $c21; $a21 = Net-Approx $n21
"E21a section 7: " + (T (Net-Line $n21 @('C1', 'C2', 'C3'))) + "  | rule 4: " + (T (Net-Line $a21 @('C1', 'C2', 'C3')))
foreach ($n in 'C1', 'C2', 'C3') { foreach ($fr in (Range-Frag $n21 $n)) { Step 'E21/a' "range $n" $fr } }
Step 'E21/a' 'C1, C2 practically equal' "``|$(Nm $n21['C2'].Mid) {-} $(Nm $n21['C1'].Mid)| = $(Nm ($n21['C2'].Mid - $n21['C1'].Mid)) < 1.0``"
Step 'E21/a' 'C3 not' "``|$(Nm $n21['C3'].Mid) {-} $(Nm $n21['C2'].Mid)| = $(Nm ($n21['C3'].Mid - $n21['C2'].Mid))``"
Check 'E21/a' 'result' (T (Net-Line $a21 @('C1', 'C2', 'C3'))) (T 'C1 {---} P1, P1{--}P2; C2 {---} P2, P1{--}P2; C3 {---} P3, P3') "$(Net-Line $a21 @('C1', 'C2', 'C3'))."
Check 'E21/a' 'wrong: section 7 as is' (T (Net-Line $n21 @('C1', 'C2'))) (T 'C1 {---} P1, P1; C2 {---} P2, P2') "$(Net-Line $n21 @('C1', 'C2')) {---} "
$eq21 = Get-Net @($c21[0], @{ Name = 'C2'; Ord = 2; G = 0.0; N = @(0, 0, 0); L = $Lst; Rho = @(0, 0, 0) }, $c21[2])
Assert 'E21/a' "exact tie: section 7 gives C1 and C2 both P$($eq21['C1'].Best)-P$($eq21['C1'].Worst) / P$($eq21['C2'].Best)-P$($eq21['C2'].Worst), order $(($eq21.Keys) -join ', ')" ($eq21['C1'].Worst -eq 1 -and $eq21['C2'].Worst -eq 1 -and $eq21['C2'].Pos -eq 2)
Step 'E21/a' 'exact tie' "P1, P1 {---} "
# (b) finish, scenarios of 07 section 8.3
$base21 = @(@{ Name = 'A'; P = 60.85; c = 100.0; s = 0.10; LastLap = 60; LastTime = 5985.00 }, @{ Name = 'B'; P = 60.847; c = 100.0; s = 0.10; LastLap = 60; LastTime = 5985.30 })
function Pace-Of2($b, $focus, $dir) { $d = Max2 (0.002 * $b.c) $b.s; if (-not $focus) { $b.c } elseif ($b.Name -eq $focus) { $b.c + $dir * $d } else { $b.c - $dir * $d } }
function Run-Scen2($bs, $t0, $Te, $focus, $dir) {
  $cars = foreach ($b in $bs) { @{ Name = $b.Name; P = $b.P; Pace = (Pace-Of2 $b $focus $dir); Rho = 0.0; Stops = @{}; LastLap = $b.LastLap; LastTime = $b.LastTime } }
  $res = Invoke-Finish $cars $t0 $Te
  $pc = @{}; foreach ($b in $bs) { $pc[$b.Name] = Pace-Of2 $b $focus $dir }
  $res | Add-Member -NotePropertyName Paces -NotePropertyValue $pc -PassThru
}
$runs21 = [ordered]@{ 'central' = Run-Scen2 $base21 6000 6010 $null 0 }
foreach ($b in $base21) { $runs21["$($b.Name) better"] = Run-Scen2 $base21 6000 6010 $b.Name (-1); $runs21["$($b.Name) worse"] = Run-Scen2 $base21 6000 6010 $b.Name 1 }
$raw21 = @{ A = @(); B = @() }; $apx21 = @{ A = @(); B = @() }; $d21 = @()
foreach ($k in $runs21.Keys) {
  $rr = $runs21[$k]; Equiv "E21/b $k" $rr
  $o = $rr.Order -split ', '; for ($i = 0; $i -lt $o.Count; $i++) { $raw21[$o[$i]] += ($i + 1) }
  $g = Fin-Approx $rr; foreach ($n in $g.Keys) { $apx21[$n] += $g[$n] }
  $d21 += [math]::Abs((Fin-T $rr 'B') - (Fin-T $rr 'A'))
  "E21b $($k.PadRight(9)) A $(Fin-Of $rr 'A') B $(Fin-Of $rr 'B') -> $($rr.Order)"
}
$c0 = $runs21['central']
Check 'E21/b' 'central finish B' (Fin-Of $c0 'B') '61@6015.30' "A {---} ``$(Fin-Of $c0 'A')``, B {---} ``$(Fin-Of $c0 'B')``;"
Check 'E21/b' 'P_A(T_exp)' (Fx $c0.PT['A'] 4) '60.9500' "``P_A(T_exp) = $(P-Frag $c0.PA['A'] 4)``, ``K = $($c0.K)``, {cy:chk} {---} A {cy:in} $(Fx $c0.Chk 2)."
Step 'E21/b' 'central difference' "{cy:diff} $(Fx ((Fin-T $c0 'B') - (Fin-T $c0 'A')) 2) "
Step 'E21/b' 'delta' "``{dl} = max(0.002{.}100, 0.10) = $(Fx (Max2 0.2 0.10) 2)``"
$ab = $runs21['A better']; $aw = $runs21['A worse']
$s21 = "{<<}A {cy:better}{>>} (A $(Fx $ab.Paces.A 2), B $(Fx $ab.Paces.B 2)) {---} A ``6000 + $(Fx (61 - 60.85) 3){.}$(Fx $ab.Paces.A 2) = $(Fx (Fin-T $ab 'A') 3)``, B ``6000 + $(Fx (61 - 60.847) 3){.}$(Fx $ab.Paces.B 2) = $(Fx (Fin-T $ab 'B') 3)``; {<<}A {cy:worse}{>>} (A $(Fx $aw.Paces.A 2), B $(Fx $aw.Paces.B 2)) {---} A $(Fx (Fin-T $aw 'A') 3), B $(Fx (Fin-T $aw 'B') 3)."
Check 'E21/b' 'A better: B time' (Fx (Fin-T $ab 'B') 3) '6015.331' $s21
Check 'E21/b' 'A worse: B time' (Fx (Fin-T $aw 'B') 3) '6015.269' $s21
$dm = $d21 | Measure-Object -Minimum -Maximum
Assert 'E21/b' "order A, B in every run, differences $(Fx $dm.Minimum 3)..$(Fx $dm.Maximum 3) < 1.0" (@($runs21.Values | Where-Object { $_.Order -ne 'A, B' }).Count -eq 0 -and $dm.Maximum -lt $EPS)
Step 'E21/b' 'difference range' "$(Fx $dm.Minimum 2){--}$(Fx $dm.Maximum 2) "
function Rng-Of($ps) { $m = $ps | Measure-Object -Minimum -Maximum; Pr $m.Minimum $m.Maximum }
Check 'E21/b' 'without rule 4' (T "A {---} $(Rng-Of $raw21.A), B {---} $(Rng-Of $raw21.B) ") (T 'A {---} P1, B {---} P2 ') "A {---} $(Rng-Of $raw21.A), B {---} $(Rng-Of $raw21.B) "
Check 'E21/b' 'with rule 4' (T "A {---} P1, $(Rng-Of $apx21.A); B {---} P2, $(Rng-Of $apx21.B), {<<}{~}{>>}") (T 'A {---} P1, P1{--}P2; B {---} P2, P1{--}P2, {<<}{~}{>>}') "A {---} P1, $(Rng-Of $apx21.A); B {---} P2, $(Rng-Of $apx21.B), {<<}{~}{>>}"

# E22: rule 7 as decided by the user: unknown service -> no / partial / full refuel, no negative fuel (cases 9, 14, 15)
$S22 = @(24, 25, 26); $lap22 = 328; $aLo22 = $lap22 - 318; $aHi22 = $lap22 - 300; $L22 = 56; $part = 9
$sr22 = Stops-Range 24 (Med $S22) 26 $aLo22 $aHi22 $L22 $lap22 0
"E22 a $aLo22..$aHi22  n $(T (Rng $sr22.N))  window $($sr22.W[0])-$($sr22.W[1])"
Step 'E22' 'a_lo' "``a_lo = $lap22 {-} 318 = $aLo22``"
Step 'E22' 'a_hi' "``a_hi = $lap22 {-} 300 = $aHi22``"
Step 'E22' 'capacity by a_lo' "``max(24, $aLo22) = $(Nm (Max2 24 $aLo22))``"
Assert 'E22' "no refuel impossible: a_hi $aHi22 > S_hi 26" ($aHi22 -gt 26)
Step 'E22' 'negative fuel at S_hi' "``26 {-} $aHi22 = $(Nm (26 - $aHi22))``"
Step 'E22' 'negative fuel at S_lo' "``24 {-} $aHi22 = $(Nm (24 - $aHi22))``"
$scen = [ordered]@{ full = { param($S) $aLo22 }; partial = { param($S) $aHi22 - $part }; minimal = { param($S) $S } }
$nScen = @{}
foreach ($k in $scen.Keys) {
  $nScen[$k] = @()
  foreach ($S in 26, 25, 24) { $ae = & $scen[$k] $S; $nn = N-Stops $L22 $S $ae; $nScen[$k] += $nn; Step 'E22' "$k S=$S" "``$(NFrag $L22 $S $ae $nn)``" }
}
"E22 scenarios (S 26/25/24): full $($nScen.full -join '/') partial $($nScen.partial -join '/') minimal $($nScen.minimal -join '/')"
Step 'E22' 'partial age' "``a_eff = $aHi22 {-} $part = $($aHi22 - $part)``"
Step 'E22' 'n_lo' "``n_lo = n(26, $aLo22) = $($sr22.N[0])``"
Step 'E22' 'n_mid' "``n_mid = n(25, min($aHi22, 25)) = $($sr22.N[1])``"
Step 'E22' 'n_hi' "``n_hi = n(24, min($aHi22, 24)) = $($sr22.N[2])``"
Check 'E22' 'stops' (T (Rng $sr22.N)) (T '3 (2{--}3)') "{->} ``$(Rng $sr22.N)``."
Assert 'E22' "every scenario inside [n_lo, n_hi] = [$($sr22.N[0]), $($sr22.N[2])]" (@($nScen.Values | ForEach-Object { $_ } | Where-Object { $_ -lt $sr22.N[0] -or $_ -gt $sr22.N[2] }).Count -eq 0)
Step 'E22' 'partial inside' "($($nScen.partial -join ', '))"
Assert 'E22' 'centre = no confirmed refuel = minimal-refuel scenario at S_mid' ($sr22.N[1] -eq $nScen.minimal[1])
Step 'E22' 'window' "``[$lap22 + max(0, 24 {-} $aHi22), $lap22 + max(0, 26 {-} $aLo22)]``"
Check 'E22' 'window' (T "$($sr22.W[0]){--}$($sr22.W[1])") (T '328{--}344') "$($sr22.W[0]){--}$($sr22.W[1])."
Step 'E22' 'window now backed by data' "$aHi22 {cy:already} ``{S^}_lo = 24``"
$nMidRef = N-Stops $L22 25 $aLo22
Check 'E22' 'wrong: centre counts the refuel' (T (Rng @($sr22.N[0], $nMidRef, $sr22.N[2]))) (T '2 (2{--}3)') "``n_mid = n(25, $aLo22) = $nMidRef``) {->} ``$(Rng @($sr22.N[0], $nMidRef, $sr22.N[2]))``"
$n8 = @($sr22.N[0], (N-Stops $L22 25 $aHi22), (N-Stops $L22 24 $aHi22))
Step 'E22' 'wrong: rule 8 by a_hi' "``$(NFrag $L22 25 $aHi22 $n8[1])``"
Check 'E22' 'wrong: rule 8 by a_hi' (T (Rng $n8)) (T '2 (2{--}2)') "{->} ``$(Rng $n8)``;"
Check 'E22' 'wrong: no clamp, window in the past' (T "$($lap22 + 24 - $aHi22){--}$($sr22.W[1])") (T '324{--}344') "$($lap22 + 24 - $aHi22){--}$($sr22.W[1]), "

# MATH-07-f1 (DL-026, DL-027): stop laps on the time line of the stint (07 section 13, "time line and effective exit").
# Independent of the closed form k_j = max(floor(P) + 1, ceil(p_exit + j*C)) of rule 11(i): this walks the line
# crossings one by one with the fuel left in the tank. Fuel now (in laps) = capacity C minus the age a of the
# scenario since its last full tank, clamped at 0 (rule 7: no negative fuel -> minimal refuel, the tank is empty now).
# The tank empties at the mark e = P + fuel; a stop is needed only if e is before the finish lap K_fin, it is made at
# the first crossing k > P with e <= k, and the next stint is counted from the mark e (rule 11 i), so e grows by C.
# The effective exit is the mark from which a full tank C leaves the same fuel now: P + fuel - C.
# -NoClamp = the literal reading "p_exit = last normal Stop" (fuel may be negative, the empty mark in the past).
function Walk-Stops([double]$P, [double]$C, [double]$age, [int]$Kfin, [switch]$NoClamp) {
  $raw = $C - $age; $fuel = if ($NoClamp) { $raw } else { [math]::Max(0.0, $raw) }
  $e = $P + $fuel; $first = $e; $laps = @()
  for ($k = [int][math]::Floor($P) + 1; $k -le $Kfin; $k++) { if ($e -lt $Kfin -and $e -le $k) { $laps += $k; $e += $C } }
  [pscustomobject]@{ Laps = $laps; Raw = $raw; Fuel = $fuel; Exit = $P + $fuel - $C; FirstMark = $first; NextMark = $e; C = $C }
}
# the three fuel scenarios of the time line on the capacities of Stops-Range (rules 7, 8, 11c):
# lo = full tank at p_U (capacity S_hi', age a_lo); mid / hi = no refuel since p_N (S_mid' / S_lo', age a_hi), clamped
function Walk-Scenarios($sr, [double]$P, [double]$aLo, [double]$aHi, [int]$Kfin) {
  [ordered]@{ lo = (Walk-Stops $P $sr.Hi $aLo $Kfin); mid = (Walk-Stops $P $sr.Mid $aHi $Kfin); hi = (Walk-Stops $P $sr.Lo $aHi $Kfin) }
}
# invariants of the time line (07 table "check and explanation", rule 11 i): p_N <= effective exit <= p_U, the tank
# empties not before P, the number of marks before K_fin = n of the scenario (n_hi without the rule 10 heuristic)
function Assert-TimeLine($id, $wk, $sr, [double]$P, [double]$pN, [double]$pU) {
  $i = 0
  foreach ($s in 'lo', 'mid', 'hi') {
    $w = $wk[$s]
    Assert $id "time line ${s}: $($w.Laps.Count) stop marks before K_fin = n_$s $($sr.N[$i])" ($w.Laps.Count -eq $sr.N[$i])
    Assert $id "time line ${s}: p_N $(Nm $pN) <= effective exit $(Nm $w.Exit) <= p_U $(Nm $pU), the tank empties at $(Nm $w.FirstMark) >= P $(Nm $P)" ($pN -le $w.Exit -and $w.Exit -le $pU -and $w.FirstMark -ge $P)
    Assert $id "time line ${s}: stop laps $($w.Laps -join ', ') after the current lap $([math]::Floor($P))" (@($w.Laps | Where-Object { $_ -le [math]::Floor($P) }).Count -eq 0)
    $i++
  }
}
# the expression of rule 11(i) as written in 07, rebuilt from the walked laps (first lap with max(next crossing, ...))
function Laps-Frag([double]$P, $w) {
  (@(for ($j = 1; $j -le $w.Laps.Count; $j++) { $c = "ceil($(Nm $w.Exit) + $(Nm ($j * $w.C)))"; if ($j -eq 1) { "``max($([math]::Floor($P) + 1), $c) = $($w.Laps[0])``" } else { "``$c = $($w.Laps[$j - 1])``" } }) -join ', ')
}
function Closed-Laps([double]$P, $w) { (@(for ($j = 1; $j -le $w.Laps.Count; $j++) { [math]::Max([math]::Floor($P) + 1, [math]::Ceiling($w.Exit + $j * $w.C)) }) -join ', ') }

# E22 stop laps (rule 11 i on the time line). p_N = the last normal Stop, p_U = the stop of unknown purpose.
$Kf22 = $lap22 + $L22; $pN22 = 300; $pU22 = 318
$wk22 = Walk-Scenarios $sr22 $lap22 $aLo22 $aHi22 $Kf22
$wm = $wk22['mid']
"E22 time line: K_fin $Kf22 | " + ((@('lo', 'mid', 'hi') | ForEach-Object { "$_ C $(Nm $wk22[$_].C) fuel $(Nm $wk22[$_].Raw) -> $(Nm $wk22[$_].Fuel) exit $(Nm $wk22[$_].Exit) stops $($wk22[$_].Laps -join ',')" }) -join ' | ')
Assert-TimeLine 'E22' $wk22 $sr22 $lap22 $pN22 $pU22
Step 'E22' 'S_mid prime' "``{S^}_mid' = max($(Nm (Med $S22)), $aLo22) = $(Nm $wm.C)``"
Step 'E22' 'no refuel at S_mid' "``$(Nm $wm.C) {-} $aHi22 = $(Nm $wm.Raw)``"
Step 'E22' 'effective age' "``a_eff = min($aHi22, $(Nm $wm.C)) = $(Nm ($lap22 - $wm.Exit))``"
Check 'E22' 'effective exit' (Nm $wm.Exit) '303' "``p_exit = $lap22 {-} $(Nm ($lap22 - $wm.Exit)) = $(Nm $wm.Exit)``"
Step 'E22' 'K_fin' "``K_fin = $lap22 + $L22 = $Kf22``"
Assert 'E22' "stop laps $($wm.Laps -join ', ') (07: 329, 353, 378)" (($wm.Laps -join ', ') -eq '329, 353, 378')
Step 'E22' 'stop laps' (Laps-Frag $lap22 $wm)
Assert 'E22' "the closed form of rule 11(i) from the effective exit gives the walked laps $(Closed-Laps $lap22 $wm)" ((Closed-Laps $lap22 $wm) -eq ($wm.Laps -join ', '))
Step 'E22' 'no fourth stop' "``$(Nm $wm.Exit) + $(Nm (($wm.Laps.Count + 1) * $wm.C)) = $(Nm $wm.NextMark)`` "
Check 'E22' 'last stint' ($Kf22 - $wm.Laps[-1]) '6' "``$Kf22 {-} $($wm.Laps[-1]) = $($Kf22 - $wm.Laps[-1])``"
$X22 = $Kf22 - $wm.Exit - $wm.C
Step 'E22' 'consistent with n_mid (rule 9)' "``X = $Kf22 {-} $(Nm $wm.Exit) {-} $(Nm $wm.C) = $(Nm $X22)``, ``ceil($(Nm $X22)/$(Nm $wm.C)) = $([math]::Ceiling($X22 / $wm.C))``"
# wrong: the literal p_exit = last normal Stop
$wl = Walk-Stops $lap22 $wm.C $aHi22 $Kf22 -NoClamp
Assert 'E22' "literal: exit $(Nm $wl.Exit) = p_N $pN22, fuel $(Nm $wl.Raw) < 0, the tank would be empty at $(Nm $wl.FirstMark) < P $lap22" ($wl.Exit -eq $pN22 -and $wl.Raw -lt 0 -and $wl.FirstMark -lt $lap22)
Step 'E22' 'literal: empty mark' "``$(Nm $wl.Exit) + $(Nm $wm.C) = $(Nm $wl.FirstMark)`` {---} {cy:on} $(Nm ($lap22 - $wl.FirstMark)) "
Step 'E22' 'literal: fuel' "``P = $lap22``, {cy:rest} ``$(Nm $wl.Raw)``"
Assert 'E22' "wrong: literal p_exit gives the stop laps $($wl.Laps -join ', ') (07: 329, 350, 375)" (($wl.Laps -join ', ') -eq '329, 350, 375')
Step 'E22' 'wrong: literal p_exit' (Laps-Frag $lap22 $wl)
Assert 'E22' "literal: the second forecast stint starts at the mark $(Nm ($wl.Exit + $wm.C)), before the first stop $($wl.Laps[0]): stints overlap" (($wl.Exit + $wm.C) -lt $wl.Laps[0])
Step 'E22' 'literal: second stint after the stop' "$($wl.Laps[1] - $wl.Laps[0]) {cy:lapof} $(Nm $wm.C)"
# the time line keeps the stop laps of E18 (Z), which did not change (E23 b: after E23 below)
$w18 = Walk-Stops $z.P $z.S $a18 $Kf0['Z']
Assert 'E18' "time line walk gives the stop laps $($w18.Laps -join ', ') = the run with the stops ($($sl -join ', ')), effective exit $(Fx $w18.Exit 2) = the observed exit" (($w18.Laps -join ', ') -eq ($sl -join ', ') -and [math]::Abs($w18.Exit - $z.Exit) -lt 1e-9)
Assert 'E18' "stop laps on the time line $($w18.Laps -join ', ') (07: 75, 100)" (($w18.Laps -join ', ') -eq '75, 100')
Step 'E18' 'stop laps on the time line' "ceil($(Fx $w18.Exit 2) + $(Nm $z.S)) = $($w18.Laps[0])`` "

# E23: rule 11 as decided by the user: representative stints, stint longer than the median, no pit in the past (cases 8, 11, 13, 16)
$firstSeen = 4; $LamMin = 60.0; $pExit = 200.05; $Kfin23 = 265
$visits23 = @(@{ Lap = 24; Normal = $true }, @{ Lap = 50; Normal = $true }, @{ Lap = 77; Normal = $true }, @{ Lap = 108; Normal = $true }, @{ Lap = 136; Normal = $true },
              @{ Lap = 145; Normal = $false }, @{ Lap = 165; Normal = $true }, @{ Lap = 200; Normal = $true })
$yellow23 = @{ 108 = 6 }; $gap23 = @{ 200 = 150.0 }    # by the visit that ends the stint: laps under yellow, data gap (s)
$st23 = @(); $prev = $null
foreach ($v in $visits23) {
  $start = if ($null -eq $prev) { $firstSeen } else { $prev.Lap }
  $why = if ($null -eq $prev) { 'incomplete' } elseif (-not $v.Normal) { 'not full' } elseif (-not $prev.Normal) { 'after unknown' } elseif ($yellow23.ContainsKey($v.Lap)) { 'yellow' } elseif ($gap23.ContainsKey($v.Lap) -and $gap23[$v.Lap] -ge $LamMin) { 'gap' } else { 'rep' }
  $st23 += [pscustomobject]@{ Len = $v.Lap - $start; Why = $why; EndsNormal = $v.Normal }
  $prev = $v
}
$cand23 = @($st23 | Where-Object { $_.Why -eq 'rep' } | ForEach-Object { $_.Len }); $half23 = 0.5 * (Med $cand23)
$rep23 = @($cand23 | Where-Object { $_ -ge $half23 })
$Slo23 = ($rep23 | Measure-Object -Minimum).Minimum; $Smid23 = Med $rep23; $Shi23 = ($rep23 | Measure-Object -Maximum).Maximum
$inc = @($st23 | Where-Object { $_.Why -eq 'incomplete' })[0].Len
"E23 stints $(($st23 | ForEach-Object { "$($_.Len):$($_.Why)" }) -join ' ')  representative $($rep23 -join ',') S $Slo23/$Smid23/$Shi23"
Check 'E23' 'stints' (($st23 | ForEach-Object { $_.Len }) -join ', ') '20, 26, 27, 31, 28, 9, 20, 35' ": $(($st23 | ForEach-Object { $_.Len }) -join ', ')."
Check 'E23' 'representative' "$Slo23/$Smid23/$Shi23" '26/27/28' "$($rep23 -join ', ') {->} ``{S^}`` lo/mid/hi = $Slo23/$Smid23/$Shi23."
Step 'E23' 'incomplete as a lower bound (rule 11b)' "``max($Shi23, $inc) = $(Nm (Max2 $Shi23 $inc))``"
Assert 'E23' "the 150 s gap is longer than Lambda_min $LamMin" ($gap23[200] -gt $LamMin)
# (a) now
$P23a = 212.05; $a23a = $P23a - $pExit; $D23a = $Kfin23 - $P23a; $lap23a = [int][math]::Floor($P23a)
$sra = Stops-Range $Slo23 $Smid23 $Shi23 $a23a $a23a $D23a $lap23a 0
"E23a a $(Fx $a23a 2) D $(Fx $D23a 2) n $(T (Rng $sra.N)) window $($sra.W[0])-$($sra.W[1])"
Step 'E23/a' 'age, distance' "``a = $(Fx $P23a 2) {-} $(Fx $pExit 2) = $(Fx $a23a 2)``, ``D = $Kfin23 {-} $(Fx $P23a 2) = $(Fx $D23a 2)``"
Step 'E23/a' 'n_lo' "``n_lo = $(NFrag $D23a $Shi23 $a23a $sra.N[0])``"
Step 'E23/a' 'n_mid' "``n_mid = $(NFrag $D23a $Smid23 $a23a $sra.N[1])``"
Step 'E23/a' 'n_hi' "``n_hi = $(NFrag $D23a $Slo23 $a23a $sra.N[2])``"
Check 'E23/a' 'stops' (T (Rng $sra.N)) (T '2 (2{--}2)') "{->} ``$(Rng $sra.N)``;"
Step 'E23/a' 'window' "``[$lap23a + $(Nm ($sra.W[0] - $lap23a)), $lap23a + $(Nm ($sra.W[1] - $lap23a))]``"
Check 'E23/a' 'window' (T "$(Nm $sra.W[0]){--}$(Nm $sra.W[1])") (T '226{--}228') "$(Nm $sra.W[0]){--}$(Nm $sra.W[1])."
# each exclusion separately: one stint returned to the estimate by mistake
function Row23($lens, $label) {
  $lo = ($lens | Measure-Object -Minimum).Minimum; $md = Med $lens; $hi = ($lens | Measure-Object -Maximum).Maximum
  $s = Stops-Range $lo $md $hi $a23a $a23a $D23a $lap23a 0
  "$label | $(Nm $lo)/$(Nm $md)/$(Nm $hi) | $(Rng $s.N) | $(Nm $s.W[0]){--}$(Nm $s.W[1]) |"
}
$rows23 = [ordered]@{}
foreach ($w in 'incomplete', 'yellow', 'after unknown', 'gap') { $ret = @($st23 | Where-Object { $_.Why -eq $w })[0].Len; $rows23[$w] = Row23 @($rep23 + $ret) "$ret" }
$rows23['former rule 6'] = Row23 @($st23 | Where-Object { $_.EndsNormal } | ForEach-Object { $_.Len }) ''
foreach ($k in $rows23.Keys) { "E23a returned $($k.PadRight(14)): $(T $rows23[$k])" }
$exp23 = [ordered]@{ 'incomplete' = '20 | 20/26.5/28 | 2 (2{--}3) | 220{--}228 |'; 'yellow' = '31 | 26/27.5/31 | 2 (2{--}2) | 226{--}231 |'; 'after unknown' = '20 | 20/26.5/28 | 2 (2{--}3) | 220{--}228 |'; 'gap' = '35 | 26/27.5/35 | 2 (1{--}2) | 226{--}235 |'; 'former rule 6' = ' | 20/27/35 | 2 (1{--}3) | 220{--}235 |' }
foreach ($k in $rows23.Keys) { Check 'E23/a' "returned: $k" (T $rows23[$k]) (T $exp23[$k]) $rows23[$k] }
# (b) later, the stint is longer than the median
$P23b = 230.05; $a23b = $P23b - $pExit; $D23b = $Kfin23 - $P23b; $lap23b = [int][math]::Floor($P23b)
$srb = Stops-Range $Slo23 $Smid23 $Shi23 $a23b $a23b $D23b $lap23b 0
$srn = Stops-Range $Slo23 $Smid23 $Shi23 $a23b $a23b $D23b $lap23b 0 -NoWiden
"E23b a $(Fx $a23b 2) S $(Nm $srb.Lo)/$(Nm $srb.Mid)/$(Nm $srb.Hi) n $(T (Rng $srb.N)) window $($srb.W[0])-$($srb.W[1]) | without widening n $(T (Rng $srn.N)) window $($srn.W[0])-$($srn.W[1])"
Step 'E23/b' 'S_lo' "``{S^}_lo = max($Slo23, $(Nm $a23b)) = $(Nm $srb.Lo)``"
Step 'E23/b' 'S_mid' "``{S^}_mid = max($Smid23, $(Nm $a23b)) = $(Nm $srb.Mid)``"
Check 'E23/b' 'S_hi widened' (Nm $srb.Hi) '33' "``{S^}_hi = max($Shi23, $(Nm $a23b) + ($(Nm $a23b) {-} $Smid23)) = $(Nm $srb.Hi)``"
Step 'E23/b' 'distance' "``D = $Kfin23 {-} $(Fx $P23b 2) = $(Fx $D23b 2)``"
Step 'E23/b' 'n_lo' "``n_lo = $(NFrag $D23b $srb.Hi $a23b $srb.N[0])``"
Step 'E23/b' 'n_mid = n_hi' "``n_mid = n_hi = $(NFrag $D23b $srb.Mid $a23b $srb.N[1])``"
Check 'E23/b' 'stops' (T (Rng $srb.N)) (T '2 (1{--}2)') "{->} ``$(Rng $srb.N)``."
Step 'E23/b' 'window' "``[$lap23b + max(0, $(Nm $srb.Lo) {-} $(Nm $a23b)), $lap23b + max(0, $(Nm $srb.Hi) {-} $(Nm $a23b))]``"
Check 'E23/b' 'window' (T "$(Nm $srb.W[0]){--}$(Nm $srb.W[1])") (T '230{--}233') "$(Nm $srb.W[0]){--}$(Nm $srb.W[1])."
Assert 'E23/b' "window starts now with data: a $(Nm $a23b) >= S_lo $Slo23" ($a23b -ge $Slo23)
Step 'E23/b' 'window start backed by data' "``a = $(Nm $a23b)`` {cy:notless} ``{S^}_lo = $Slo23``"
# planned stop laps in the DES (rule 11 i)
$k23 = @(); for ($j = 1; $j -le $srb.N[1]; $j++) { $k23 += [math]::Max($lap23b + 1, [math]::Ceiling($pExit + $j * $srb.Mid)) }
Assert 'E23/b' "stop laps $($k23 -join ', ') are after the current lap $lap23b and not after K_fin $Kfin23" (@($k23 | Where-Object { $_ -le $lap23b -or $_ -gt $Kfin23 }).Count -eq 0)
Check 'E23/b' 'first stop lap' $k23[0] '231' "``max($($lap23b + 1), ceil($(Fx $pExit 2) + $(Nm $srb.Mid))) = $($k23[0])``"
Check 'E23/b' 'second stop lap' $k23[1] '261' "``ceil($(Fx $pExit 2) + $(Nm (2 * $srb.Mid))) = $($k23[1])``"
$lastStint = $Kfin23 - ($pExit + $srb.N[1] * $srb.Mid)
Check 'E23/b' 'last stint' (Fx $lastStint 2) '4.95' "``$Kfin23 {-} $(Fx ($pExit + $srb.N[1] * $srb.Mid) 2) = $(Fx $lastStint 2)``"
$dT = ($k23[0] - $P23b) * 1.0
Check 'E23/b' 'pace +1 s/lap moves the time, not the lap' (Fx $dT 2) '0.95' "``$(Fx ($k23[0] - $P23b) 2){.}1 = $(Fx $dT 2)``"
Step 'E23/b' 'wrong: no widening n_lo' "``n_lo = n($(Nm $srn.Hi), $(Nm $a23b)) = $($srn.N[0])``"
Check 'E23/b' 'wrong: no widening' (T (Rng $srn.N)) (T '2 (2{--}2)') "{->} ``$(Rng $srn.N)``, "
Check 'E23/b' 'wrong: no widening window' (T "$(Nm $srn.W[0]){--}$(Nm $srn.W[1])") (T '230{--}230') " $(Nm $srn.W[0]){--}$(Nm $srn.W[1]) {---} "
$kOld = [math]::Ceiling($pExit + $Smid23)
Assert 'E23/b' "former rule 11 without rule 8 puts the pit in the past: lap $kOld <= $lap23b" ($kOld -le $lap23b)
Check 'E23/b' 'former rule 11: pit in the past' $kOld '228' "``ceil($(Fx $pExit 2) + $Smid23) = $kOld``"
Step 'E23/b' 'changed: was / became' "{cy:was} $kOld {->} {cy:became} $($k23[0])."

# MATH-07-f1: the time line keeps the stop laps of E23 (b), which did not change (no event after the last normal Stop)
$w23 = Walk-Stops $P23b $srb.Mid $a23b $Kfin23
Assert 'E23/b' "time line: effective exit $(Fx $w23.Exit 2) = the observed exit $(Fx $pExit 2) (no event after the last normal Stop)" ([math]::Abs($w23.Exit - $pExit) -lt 1e-9)
Assert 'E23/b' "stop laps on the time line $($w23.Laps -join ', ') (07: 231, 261)" (($w23.Laps -join ', ') -eq '231, 261')
Step 'E23/b' 'stop laps on the time line' (Laps-Frag $P23b $w23)
Assert 'E23/b' "time line: $($w23.Laps.Count) stop marks before K_fin = n_mid $($srb.N[1])" ($w23.Laps.Count -eq $srb.N[1])

# E24 (MATH-07-f1, DL-027): car in the box before the telemetry is lost, gap 20 s (cases 15, 16; rules 7, 8, 10, 11 h, i).
# Rule 11(h) as decided by the user: the case is chosen by the state of the car on the edges of the gap, not by the length
# alone. h1: pit lane or box on an edge -> visit with an unknown end, stop of unknown purpose (rule 7), any length.
# h2: track on both edges, gap not shorter than Lambda_min (60 s without observations) -> the stint is split, rule 7 for fuel.
# h3: track on both edges, shorter gap -> no visit, not split; centre as without the gap (signed assumption), the range is
# the envelope of the calculation without the gap and of rule 7 with a_lo from the end of the gap.
function Gap-Case([string]$edge0, [string]$edge1, [double]$sec, [double]$lamMin) {
  if ($edge0 -ne 'track' -or $edge1 -ne 'track') { 'h1' } elseif ($sec -ge $lamMin) { 'h2' } else { 'h3' }
}
$S24 = @(30, 31, 32); $lap24 = 432; $L24 = 64; $Kf24 = $lap24 + $L24; $pN24 = 400; $g24 = 420; $gap24 = 20.0; $Lam24 = 25.0
$caseX = Gap-Case 'box' 'track' $gap24 $Lam24; $caseY = Gap-Case 'track' 'track' $gap24 $Lam24
Assert 'E24' "X (box before the gap, track after, 20 s < Lambda_min $Lam24 s): case $caseX = h1, the threshold does not apply" ($caseX -eq 'h1' -and (Gap-Case 'box' 'track' 1.0 $Lam24) -eq 'h1' -and (Gap-Case 'track' 'pit' 1.0 $Lam24) -eq 'h1')
Assert 'E24' "Y (track on both edges, 20 s): case $caseY = h3; without observations (60 s) also h3" ($caseY -eq 'h3' -and (Gap-Case 'track' 'track' $gap24 60.0) -eq 'h3')
Assert 'E23' "the 150 s gap on track is not shorter than Lambda_min $LamMin s: case $(Gap-Case 'track' 'track' $gap23[200] $LamMin) = h2" ((Gap-Case 'track' 'track' $gap23[200] $LamMin) -eq 'h2')
Step 'E24' 'K_fin' "``K_fin = $lap24 + $L24 = $Kf24``"
# (a) X: rule 7 with p_U = the first mark observed after the gap (the exit was not later)
$aLo24 = $lap24 - $g24; $aHi24 = $lap24 - $pN24; $Smid24 = Med $S24
$sa = Stops-Range 30 $Smid24 32 $aLo24 $aHi24 $L24 $lap24 0
"E24a case $caseX a $aLo24..$aHi24 S $(Nm $sa.Lo)/$(Nm $sa.Mid)/$(Nm $sa.Hi) n $(T (Rng $sa.N)) window $($sa.W[0])-$($sa.W[1])"
Step 'E24/a' 'ages' "``a_lo = $lap24 {-} $g24 = $aLo24``, ``a_hi = $lap24 {-} $pN24 = $aHi24``"
Step 'E24/a' 'capacity by a_lo (rule 8)' "``max(30, $aLo24) = $(Nm (Max2 30 $aLo24))``"
Assert 'E24/a' "rule 11(c) not active: a_lo $aLo24 <= S_mid $(Nm $Smid24)" ($aLo24 -le $Smid24 -and $sa.Hi -eq 32)
Step 'E24/a' 'rule 11(c) not active' "``a_lo = $aLo24`` {cy:notmore} ``{S^}_mid = $(Nm $Smid24)``"
Step 'E24/a' 'no refuel' ((@(32, 31, 30) | ForEach-Object { "``$_ {-} $aHi24 = $(Nm ($_ - $aHi24))``" }) -join ', ')
Step 'E24/a' 'n_lo' "``n_lo = $(NFrag $L24 $sa.Hi $aLo24 $sa.N[0])``"
$am = [math]::Min($aHi24, $sa.Mid); $ah = [math]::Min($aHi24, $sa.Lo)
Step 'E24/a' 'n_mid' "``n_mid = n($(Nm $sa.Mid), min($aHi24, $(Nm $sa.Mid))) = ceil(($L24 {-} $(Nm ($sa.Mid - $am)))/$(Nm $sa.Mid)) = $($sa.N[1])``"
Step 'E24/a' 'n_hi' "``n_hi = n($(Nm $sa.Lo), min($aHi24, $(Nm $sa.Lo))) = ceil(($L24 {-} $(Nm ($sa.Lo - $ah)))/$(Nm $sa.Lo)) = $($sa.N[2])``"
Check 'E24/a' 'stops' (T (Rng $sa.N)) (T '3 (2{--}3)') "{->} ``$(Rng $sa.N)``."
Step 'E24/a' 'window rule 7' "``[$lap24 + max(0, $(Nm $sa.Lo) {-} $aHi24), $lap24 + max(0, $(Nm $sa.Hi) {-} $aLo24)]``"
Check 'E24/a' 'window' (T "$($sa.W[0]){--}$($sa.W[1])") (T '432{--}452') "$($sa.W[0]){--}$($sa.W[1])."
Assert 'E24/a' "window starts now with data (rule 10): a_hi $aHi24 > S_lo $(Nm $sa.Lo)" ($aHi24 -gt $sa.Lo -and $sa.W[0] -eq $lap24)
Step 'E24/a' 'window now backed by data' "$aHi24 {cy:already} ``{S^}_lo = $(Nm $sa.Lo)``"
$wka = Walk-Scenarios $sa $lap24 $aLo24 $aHi24 $Kf24; $wa = $wka['mid']
"E24a time line: K_fin $Kf24 | " + ((@('lo', 'mid', 'hi') | ForEach-Object { "$_ C $(Nm $wka[$_].C) fuel $(Nm $wka[$_].Raw) -> $(Nm $wka[$_].Fuel) exit $(Nm $wka[$_].Exit) stops $($wka[$_].Laps -join ',')" }) -join ' | ')
Assert-TimeLine 'E24/a' $wka $sa $lap24 $pN24 $g24
Step 'E24/a' 'effective age' "``a_eff = min($aHi24, $(Nm $wa.C)) = $(Nm ($lap24 - $wa.Exit))``"
Check 'E24/a' 'effective exit' (Nm $wa.Exit) '401' "``p_exit = $lap24 {-} $(Nm ($lap24 - $wa.Exit)) = $(Nm $wa.Exit)``"
Assert 'E24/a' "stop laps $($wa.Laps -join ', ') (07: 433, 463, 494)" (($wa.Laps -join ', ') -eq '433, 463, 494')
Step 'E24/a' 'stop laps' (Laps-Frag $lap24 $wa)
Assert 'E24/a' "the closed form of rule 11(i) gives the walked laps $(Closed-Laps $lap24 $wa)" ((Closed-Laps $lap24 $wa) -eq ($wa.Laps -join ', '))
Check 'E24/a' 'last stint' ($Kf24 - $wa.Laps[-1]) '2' "``$Kf24 {-} $($wa.Laps[-1]) = $($Kf24 - $wa.Laps[-1])``"
$X24 = $Kf24 - $wa.Exit - $wa.C
Step 'E24/a' 'consistent with n_mid (rule 9)' "``X = $Kf24 {-} $(Nm $wa.Exit) {-} $(Nm $wa.C) = $(Nm $X24)``, ``ceil($(Nm $X24)/$(Nm $wa.C)) = $([math]::Ceiling($X24 / $wa.C))``"
# wrong for X: "a gap shorter than Lambda_min cannot hide a stop" (the visit before the gap is lost, the stint is continuous)
$se = Stops-Range 30 $Smid24 32 $aHi24 $aHi24 $L24 $lap24 0
"E24 without the gap: S $(Nm $se.Lo)/$(Nm $se.Mid)/$(Nm $se.Hi) n $(T (Rng $se.N)) window $($se.W[0])-$($se.W[1])"
Step 'E24/a' 'wrong: rule 11(c) widening' "``max($(Nm (Max2 32 $aHi24)), $aHi24 + ($aHi24 {-} $(Nm $Smid24))) = $(Nm $se.Hi)``"
Step 'E24/a' 'wrong: n_lo' "``n_lo = $(NFrag $L24 $se.Hi $aHi24 $se.N[0])``"
Check 'E24/a' 'wrong: short gap hides no stop' (T (Rng $se.N)) (T '2 (2{--}2)') "``n_mid = n_hi = $(NFrag $L24 $se.Mid $aHi24 $se.N[1])`` {->} ``$(Rng $se.N)``, {cy:win} $($se.W[0]){--}$($se.W[1])"
# (b) Y: rule 11(h3): centre as without the gap (signed assumption), the range = envelope with rule 7 from the end of the gap
Step 'E24/b' 'centre as without the gap' "``a = $aHi24``, ``{S^}`` lo/mid/hi = $(Nm $se.Lo)/$(Nm $se.Mid)/$(Nm $se.Hi), ``$(Rng $se.N)``, {cy:win} $($se.W[0]){--}$($se.W[1])"
$wkb = Walk-Scenarios $se $lap24 $aHi24 $aHi24 $Kf24; $wb = $wkb['mid']
"E24b time line (centre, no gap): " + ((@('lo', 'mid', 'hi') | ForEach-Object { "$_ C $(Nm $wkb[$_].C) exit $(Nm $wkb[$_].Exit) stops $($wkb[$_].Laps -join ',')" }) -join ' | ')
Assert-TimeLine 'E24/b' $wkb $se $lap24 $pN24 $pN24
Assert 'E24/b' "stop laps of the centre $($wb.Laps -join ', ') (07: 433, 464)" (($wb.Laps -join ', ') -eq '433, 464')
Step 'E24/b' 'stop laps (centre)' (Laps-Frag $lap24 $wb)
Assert 'E24/b' "no third stop: the next mark $(Nm $wb.NextMark) is not before K_fin $Kf24" ($wb.NextMark -ge $Kf24)
Step 'E24/b' 'no third stop' "``$(Nm $wb.Exit) + $(Nm (($wb.Laps.Count + 1) * $wb.C)) = $(Nm $wb.NextMark)``"
Check 'E24/b' 'if there was service in the gap: stops' (T (Rng $sa.N)) (T '3 (2{--}3)') "``$(Rng $sa.N)``, {cy:win} $($sa.W[0]){--}$($sa.W[1])"
Check 'E24/b' 'if there was service in the gap: window' (T "$($sa.W[0]){--}$($sa.W[1])") (T '432{--}452') "``$(Rng $sa.N)``, {cy:win} $($sa.W[0]){--}$($sa.W[1])"
$env24 = @([math]::Min($se.N[0], $sa.N[0]), $se.N[1], [math]::Max($se.N[2], $sa.N[2])); $envW = @([math]::Min($se.W[0], $sa.W[0]), [math]::Max($se.W[1], $sa.W[1]))
$envFrag = "``n_lo = min($($se.N[0]), $($sa.N[0])) = $($env24[0])``, ``n_hi = max($($se.N[2]), $($sa.N[2])) = $($env24[2])``, {cy:centre} $($env24[1]) {->} ``$(Rng $env24)``; {cy:win} ``[min($($se.W[0]), $($sa.W[0])), max($($se.W[1]), $($sa.W[1]))]`` {---} {cy:laps} $($envW[0]){--}$($envW[1])."
Check 'E24/b' 'envelope: stops' (T (Rng $env24)) (T '2 (2{--}3)') $envFrag
Check 'E24/b' 'envelope: window' (T "$($envW[0]){--}$($envW[1])") (T '432{--}452') $envFrag
Assert 'E24/b' "envelope contains both calculations and keeps the centre without the gap" ($env24[0] -le $se.N[0] -and $env24[0] -le $sa.N[0] -and $env24[2] -ge $se.N[2] -and $env24[2] -ge $sa.N[2] -and $env24[1] -eq $se.N[1] -and $envW[0] -le $sa.W[0] -and $envW[1] -ge $sa.W[1])
Check 'E24/b' 'wrong: short gap hides no stop' (T (Rng $se.N)) (T '2 (2{--}2)') "``$(Rng $se.N)``, {cy:win} $($se.W[0]){--}$($se.W[1])"
Check 'E24/b' 'wrong: rule 7 as a whole' (T (Rng $sa.N)) (T '3 (2{--}3)') "``$(Rng $sa.N)`` {---} "

if ($script:fails -gt 0) { "E10+ : $($script:fails) of $($script:checks) checks MISMATCH"; exit 1 } else { "E10+ : all $($script:checks) checks match 07 section 13" }
