# Independent hand-arithmetic check of the worked examples E1-E9 in docs/race-control/07-STRATEGY-MATHEMATICS.md.
# Not production code and not used by tests: test expectations are literals copied from 07. Prints the numbers to compare by eye.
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
# from the text. Each result is compared with an expected literal AND the literal must appear in the text
# of that example in 07 section 13. Any mismatch -> exit code 1. E1-E9 above are untouched.
# =====================================================================================================
$inv = [Globalization.CultureInfo]::InvariantCulture
$ND = [string][char]0x2013   # en dash used in 07 ranges ("P1-P2" is written with an en dash there)
$MN = [string][char]0x2212   # minus sign used in 07
function Fx([double]$x, [int]$d) { $x.ToString('F' + $d, $inv) }
function Pr($lo, $hi) { if ($lo -eq $hi) { "P$lo" } else { "P$lo$($ND)P$hi" } }
function Med($xs) { $s = @($xs | Sort-Object); $c = $s.Count; if ($c % 2) { [double]$s[($c - 1) / 2] } else { ([double]$s[$c / 2 - 1] + [double]$s[$c / 2]) / 2 } }

$docPath = Join-Path $PSScriptRoot '..\07-STRATEGY-MATHEMATICS.md'
$doc = [IO.File]::ReadAllText($docPath, [Text.Encoding]::UTF8)
$sec13 = $doc.Substring($doc.IndexOf("`n## 13."))
function Get-Block($id) {
  $i = $sec13.IndexOf("**$id.")
  if ($i -lt 0) { return '' }
  $j = $sec13.IndexOf("`n**E", $i + 4)
  if ($j -lt 0) { $sec13.Substring($i) } else { $sec13.Substring($i, $j - $i) }
}
$script:fails = 0
function Check($id, $what, $actual, $expected) {
  $a = [string]$actual; $e = [string]$expected
  $inDoc = (Get-Block $id).Contains($e)
  $st = if ($a -eq $e -and $inDoc) { 'ok' } else { $script:fails++; 'MISMATCH' }
  "   [$st] $id $what = $a (07: $e$(if (-not $inDoc) { ', NOT FOUND in text' }))"
}

# --- generic helpers (07 sections 5.2, 7, 8.2 with the rules 1-9 of section 13) ---
# remaining stops with capacity S and stint age a; capacity grows to the age already driven (rule 8)
function N-Stops([double]$L, [double]$S, [double]$a) { $Sg = [math]::Max($S, $a); [math]::Max(0, [math]::Ceiling(($L - ($Sg - $a)) / $Sg)) }
# rest of the current pit visit, 07 section 7
function Rho([double]$ELL, [double]$t, [double]$tIn, [double]$R, [double]$P, [double]$pIn, [double]$pOut) {
  [math]::Max(0.0, $ELL - (($t - $tIn) - $R * ($P - $pIn) / ($pOut - $pIn)))
}
function Rho-Raw([double]$ELL, [double]$t, [double]$tIn, [double]$R, [double]$P, [double]$pIn, [double]$pOut) {
  $ELL - (($t - $tIn) - $R * ($P - $pIn) / ($pOut - $pIn))
}
# net time and net position, 07 section 7 (ties -> actual position, rule 4)
function Get-Net($cars) {
  $rows = foreach ($c in $cars) {
    [pscustomobject]@{ Name = $c.Name; Act = $c.Act
      Mid = $c.G + $c.Rho[1] + $c.N[1] * $c.L[1]; Lo = $c.G + $c.Rho[0] + $c.N[0] * $c.L[0]; Hi = $c.G + $c.Rho[2] + $c.N[2] * $c.L[2] }
  }
  $ord = @($rows | Sort-Object @{ e = { [math]::Round($_.Mid, 3) } }, @{ e = { $_.Act } })
  $res = [ordered]@{}; $pos = 1
  foreach ($r in $ord) {
    $best = 1 + @($rows | Where-Object { $_.Name -ne $r.Name -and $_.Hi -lt $r.Lo }).Count
    $worst = 1 + @($rows | Where-Object { $_.Name -ne $r.Name -and $_.Lo -lt $r.Hi }).Count
    $res[$r.Name] = [pscustomobject]@{ Pos = $pos; Best = $best; Worst = $worst; Mid = $r.Mid; Lo = $r.Lo; Hi = $r.Hi; Gap = $r.Mid - $ord[0].Mid }
    $pos++
  }
  $res
}
# line crossings from now: rho goes to the first crossing (rule 2), planned stop losses to their laps
function Get-Crossings($car, [double]$t0, [double]$tEnd) {
  $k = [math]::Floor($car.P) + 1
  $tau = $t0 + ($k - $car.P) * $car.Pace + $car.Rho
  if ($car.Stops.ContainsKey([int]$k)) { $tau += $car.Stops[[int]$k] }
  $out = @(, @($k, $tau))
  while ($tau -lt $tEnd) { $k++; $tau += $car.Pace; if ($car.Stops.ContainsKey([int]$k)) { $tau += $car.Stops[[int]$k] }; $out += , @($k, $tau) }
  , $out
}
function Get-ProgressAt($car, $cr, [double]$t0, [double]$T) {
  $pp = $car.P; $pt = $t0
  foreach ($x in $cr) { if ($x[1] -ge $T) { return $pp + ($x[0] - $pp) * ($T - $pt) / ($x[1] - $pt) }; $pp = $x[0]; $pt = $x[1] }
}
# timed race finish (07 section 8.1/8.2 with rule 3). $FixedLeader = name -> the WRONG rule "leader fixed in advance"
function Invoke-Finish($cars, [double]$t0, [double]$Texp, [switch]$ExtraLap, [string]$FixedLeader) {
  $cr = @{}; $pT = @{}
  foreach ($c in $cars) { $cr[$c.Name] = Get-Crossings $c $t0 ($Texp + 500); $pT[$c.Name] = Get-ProgressAt $c $cr[$c.Name] $t0 $Texp }
  if ($FixedLeader) {
    $first = @($cr[$FixedLeader] | Where-Object { $_[1] -ge $Texp })[0]
    $chk = $first[1]; $K = $first[0]
  } else {
    $K = [math]::Ceiling(($pT.Values | Measure-Object -Maximum).Maximum)
    if ($ExtraLap) { $K++ }
    $chk = ($cars | ForEach-Object { @($cr[$_.Name] | Where-Object { $_[0] -eq $K })[0][1] } | Measure-Object -Minimum).Minimum
  }
  $fin = foreach ($c in $cars) {
    $f = @($cr[$c.Name] | Where-Object { $_[1] -ge $chk })[0]
    [pscustomobject]@{ Name = $c.Name; Laps = $f[0]; Time = $f[1]; P0 = $c.P }
  }
  $ord = @($fin | Sort-Object @{ e = { $_.Laps }; Descending = $true }, @{ e = { [math]::Round($_.Time, 3) } }, @{ e = { $_.P0 }; Descending = $true })
  [pscustomobject]@{ K = $K; Chk = $chk; Order = ($ord.Name -join ', '); Fin = $ord; PT = $pT }
}
function Fin-Of($r, $name) { $f = @($r.Fin | Where-Object { $_.Name -eq $name })[0]; "$($f.Laps)@$(Fx $f.Time 2)" }

"--- E10 and later (07 section 13) ---"

# E10: current pit counted once (case 1) and never negative (case 2)
$ELL = @(47.20, 51.20, 55.20); $Lst = @(57.0, 60.0, 63.0)
$tIn = 5000.00; $pIn = 47.95; $pOutMed = 48.05; $Rsec = 14.60; $PD = 47.99
$t1 = 5030.00; $t2 = 5070.00; $G1 = 70.00
$Kfin = 98; $Sd = Med @(30, 30); $prevExit = 19.95
$rho1 = @($ELL | ForEach-Object { Rho $_ $t1 $tIn $Rsec $PD $pIn $pOutMed })
$rho2 = @($ELL | ForEach-Object { Rho $_ $t2 $tIn $Rsec $PD $pIn $pOutMed })
$raw2 = Rho-Raw $ELL[1] $t2 $tIn $Rsec $PD $pIn $pOutMed
$nOk = [math]::Max(0, [math]::Ceiling((($Kfin - $pOutMed) - $Sd) / $Sd))      # rule 1: new stint starts at p_out, a = 0
$aOld = $PD - $prevExit; $nBad = N-Stops ($Kfin - $PD) $Sd $aOld               # wrong: the visit is still a future stop
$R1 = @(0..2 | ForEach-Object { $rho1[$_] + $nOk * $Lst[$_] }); $R1bad = $rho1[1] + $nBad * $Lst[1]
$G2 = $G1 + ($t2 - $t1)                                                         # standing still: G grows 1:1
$R2 = @(0..2 | ForEach-Object { $rho2[$_] + $nOk * $Lst[$_] })
"E10 rho(5030) $(Fx $rho1[1] 2) [$(Fx $rho1[0] 2)..$(Fx $rho1[2] 2)]  n $nOk (wrong $nBad)  R $(Fx $R1[1] 2) [$(Fx $R1[0] 2)..$(Fx $R1[2] 2)] (wrong $(Fx $R1bad 2))  NT $(Fx ($G1 + $R1[1]) 2)"
"E10 rho(5070) $(Fx $rho2[1] 2) [$(Fx $rho2[0] 2)..$(Fx $rho2[2] 2)] raw $(Fx $raw2 2)  R $(Fx $R2[1] 2)  G $(Fx $G2 2)  NT $(Fx ($G2 + $R2[1]) 2)  dNT $(Fx (($G2 + $R2[1]) - ($G1 + $R1[1])) 2)  NT-unclipped $(Fx ($G2 + $raw2 + $nOk * $Lst[1]) 2)"
Check 'E10' 'rho(5030)' (Fx $rho1[1] 2) '27.04'
Check 'E10' 'rho(5030) range' "$(Fx $rho1[0] 2)..$(Fx $rho1[2] 2)" '23.04..31.04'
Check 'E10' 'remaining stops' $nOk '1'
Check 'E10' 'R(5030)' (Fx $R1[1] 2) '87.04'
Check 'E10' 'R(5030) range' "$(Fx $R1[0] 2)..$(Fx $R1[2] 2)" '80.04..94.04'
Check 'E10' 'R double-counted' (Fx $R1bad 2) '147.04'
Check 'E10' 'NT(5030)' (Fx ($G1 + $R1[1]) 2) '157.04'
Check 'E10' 'rho(5070) raw' (Fx $raw2 2).Replace('-', $MN) "$($MN)12.96"
Check 'E10' 'rho(5070)' "$(Fx $rho2[0] 2)..$(Fx $rho2[2] 2)" '0.00..0.00'
Check 'E10' 'NT(5070)' (Fx ($G2 + $R2[1]) 2) '170.00'
Check 'E10' 'NT growth' (Fx (($G2 + $R2[1]) - ($G1 + $R1[1])) 2) '12.96'

# E11: checkered by the absolute leader by progress, not by CarIdxPosition during a pit (case 3)
$cA = @{ Name = 'A'; P = 70.95; Pace = 100.0; Rho = 40.0; Stops = @{} }
$cB = @{ Name = 'B'; P = 70.70; Pace = 101.0; Rho = 0.0; Stops = @{} }
$r = Invoke-Finish @($cA, $cB) 7000 (7000 + 230)
$w = Invoke-Finish @($cA, $cB) 7000 (7000 + 230) -FixedLeader 'A'
"E11 P(T_exp): A $(Fx $r.PT['A'] 4) B $(Fx $r.PT['B'] 4)  K $($r.K) chk $(Fx $r.Chk 2)  A $(Fin-Of $r 'A') B $(Fin-Of $r 'B') order $($r.Order)  | wrong (CarIdxPosition A): chk $(Fx $w.Chk 2) A $(Fin-Of $w 'A') B $(Fin-Of $w 'B')"
Check 'E11' 'P_A(T_exp)' (Fx $r.PT['A'] 4) '72.8500'
Check 'E11' 'P_B(T_exp)' (Fx $r.PT['B'] 4) '72.9772'
Check 'E11' 'checkered' (Fx $r.Chk 2) '7232.30'
Check 'E11' 'B finish' (Fin-Of $r 'B') '73@7232.30'
Check 'E11' 'A finish' (Fin-Of $r 'A') '73@7245.00'
Check 'E11' 'wrong B finish' (Fin-Of $w 'B') '74@7333.30'

# E12: leader changes in the last lap before 0 (a) and after 0 before the line (b) (case 4)
$cA = @{ Name = 'A'; P = 71.50; Pace = 100.0; Rho = 0.0; Stops = @{ 72 = 60.0 } }
$cB = @{ Name = 'B'; P = 71.40; Pace = 101.0; Rho = 0.0; Stops = @{} }
$r = Invoke-Finish @($cA, $cB) 7000 7100
$w = Invoke-Finish @($cA, $cB) 7000 7100 -FixedLeader 'A'
$x = Invoke-Finish @($cA, $cB) 7000 7100 -ExtraLap
"E12a P(T_exp): A $(Fx $r.PT['A'] 4) B $(Fx $r.PT['B'] 4)  K $($r.K) chk $(Fx $r.Chk 2)  B $(Fin-Of $r 'B') A $(Fin-Of $r 'A')  | wrong (leader fixed now = A): A $(Fin-Of $w 'A') B $(Fin-Of $w 'B')  | +1 lap: B $(Fin-Of $x 'B') A $(Fin-Of $x 'A')"
Check 'E12' 'a: P_A(T_exp)' (Fx $r.PT['A'] 4) '71.9545'
Check 'E12' 'a: P_B(T_exp)' (Fx $r.PT['B'] 4) '72.3901'
Check 'E12' 'a: B finish' (Fin-Of $r 'B') '73@7161.60'
Check 'E12' 'a: A finish' (Fin-Of $r 'A') '73@7210.00'
Check 'E12' 'a: wrong A finish' (Fin-Of $w 'A') '72@7110.00'
Check 'E12' 'a: +1 lap B' (Fin-Of $x 'B') '74@7262.60'
Check 'E12' 'a: +1 lap A' (Fin-Of $x 'A') '74@7310.00'
$cA = @{ Name = 'A'; P = 72.20; Pace = 100.0; Rho = 0.0; Stops = @{ 73 = 60.0 } }
$cB = @{ Name = 'B'; P = 71.70; Pace = 100.0; Rho = 0.0; Stops = @{} }
$r = Invoke-Finish @($cA, $cB) 7000 7100
$lead = if ($r.PT['A'] -gt $r.PT['B']) { 'A' } else { 'B' }
$w = Invoke-Finish @($cA, $cB) 7000 7100 -FixedLeader $lead
"E12b P(T_exp): A $(Fx $r.PT['A'] 4) B $(Fx $r.PT['B'] 4) (diff $(Fx ([math]::Abs($r.PT['A'] - $r.PT['B'])) 4))  K $($r.K) chk $(Fx $r.Chk 2)  B $(Fin-Of $r 'B') A $(Fin-Of $r 'A')  | literal 8.2 (leader at T_exp = $lead): A $(Fin-Of $w 'A') B $(Fin-Of $w 'B')"
Check 'E12' 'b: P_A(T_exp)' (Fx $r.PT['A'] 4) '72.7714'
Check 'E12' 'b: P_B(T_exp)' (Fx $r.PT['B'] 4) '72.7000'
Check 'E12' 'b: B finish' (Fin-Of $r 'B') '73@7130.00'
Check 'E12' 'b: A finish' (Fin-Of $r 'A') '73@7140.00'
Check 'E12' 'b: literal 8.2 B finish' (Fin-Of $w 'B') '74@7230.00'
# consistency: the rule 3 reproduces E5 (A, C, B; checkered 36 laps at 3660)
$e5 = Invoke-Finish @(@{ Name = 'A'; P = 33.40; Pace = 100.0; Rho = 0.0; Stops = @{} }, @{ Name = 'B'; P = 33.10; Pace = 99.0; Rho = 0.0; Stops = @{ 36 = 55.0 } }, @{ Name = 'C'; P = 32.95; Pace = 101.0; Rho = 0.0; Stops = @{} }) 3400 3600
"E5 under rule 3: K $($e5.K) chk $(Fx $e5.Chk 2) order $($e5.Order) (must equal E5: 36, 3660.00, A, C, B)"
if ($e5.K -ne 36 -or $e5.Order -ne 'A, C, B') { $script:fails++; "   [MISMATCH] E5 under rule 3" }

# E13: equal predicted finish times and the tie rule, the same in every scenario (case 5)
$base = @(@{ Name = 'A'; P = 60.90; c = 100.0; s = 0.10 }, @{ Name = 'C'; P = 60.245; c = 100.0; s = 0.10 }, @{ Name = 'D'; P = 60.10; c = 95.0; s = 0.10 })
function Run-Scen($focus, $dir) {
  $cars = foreach ($b in $base) {
    $d = [math]::Max(0.002 * $b.c, $b.s)
    $pace = if (-not $focus) { $b.c } elseif ($b.Name -eq $focus) { $b.c + $dir * $d } else { $b.c - $dir * $d }
    @{ Name = $b.Name; P = $b.P; Pace = $pace; Rho = 0.0; Stops = @{} }
  }
  Invoke-Finish $cars 5000 5150
}
$runs = [ordered]@{ 'central' = Run-Scen $null 0 }
foreach ($b in $base) { $runs["$($b.Name) better"] = Run-Scen $b.Name (-1); $runs["$($b.Name) worse"] = Run-Scen $b.Name 1 }
$posBy = @{}; foreach ($b in $base) { $posBy[$b.Name] = @() }
foreach ($k in $runs.Keys) {
  $o = $runs[$k].Order -split ', '
  for ($i = 0; $i -lt $o.Count; $i++) { $posBy[$o[$i]] += ($i + 1) }
  "E13 $($k.PadRight(9)) chk $(Fx $runs[$k].Chk 2)  C $(Fin-Of $runs[$k] 'C') D $(Fin-Of $runs[$k] 'D') -> $($runs[$k].Order)"
}
$c0 = $runs['central']
Check 'E13' 'checkered' (Fx $c0.Chk 2) '5210.00'
Check 'E13' 'C finish' (Fin-Of $c0 'C') '63@5275.50'
Check 'E13' 'D finish' (Fin-Of $c0 'D') '63@5275.50'
Check 'E13' 'central order' $c0.Order 'A, C, D'
Check 'E13' 'A better: C finish' (Fin-Of $runs['A better'] 'C') '63@5276.05'
Check 'E13' 'A better: D finish' (Fin-Of $runs['A better'] 'D') '63@5276.05'
Check 'E13' 'A better order' $runs['A better'].Order 'A, C, D'
Check 'E13' 'C worse order' $runs['C worse'].Order 'A, D, C'
foreach ($n in 'A', 'C', 'D') {
  $m = $posBy[$n] | Measure-Object -Minimum -Maximum
  Check 'E13' "$n range" (Pr $m.Minimum $m.Maximum) $(if ($n -eq 'A') { 'P1' } else { "P2$($ND)P3" })
}

# E14: overlapping net ranges, tie of NT mid, positions only inside the class (cases 6, 12)
$gt3 = @(
  @{ Name = 'J'; Act = 1; G = 0.0; N = @(2, 2, 2); L = $Lst; Rho = @(0, 0, 0) },
  @{ Name = 'F'; Act = 2; G = 30.0; N = @(1, 1, 1); L = $Lst; Rho = @(0, 0, 0) },
  @{ Name = 'H'; Act = 3; G = 60.0; N = @(1, 1, 1); L = $Lst; Rho = @(0, 0, 0) })
$q = @{ Name = 'Q'; Act = 0; G = 0.0; N = @(1, 1, 1); L = $Lst; Rho = @(0, 0, 0) }   # GTP class leader (its own G)
$net = Get-Net $gt3; $mixed = Get-Net ($gt3 + , $q)
foreach ($k in $net.Keys) { $v = $net[$k]; "E14 $k NT $(Fx $v.Mid 0) [$(Fx $v.Lo 0)..$(Fx $v.Hi 0)] net P$($v.Pos) +$(Fx $v.Gap 0) range $(Pr $v.Best $v.Worst)" }
"E14 wrong (GTP car Q mixed in): " + (($mixed.Keys | ForEach-Object { "$_ P$($mixed[$_].Pos)" }) -join ', ')
Check 'E14' 'F' "P$($net['F'].Pos), $(Pr $net['F'].Best $net['F'].Worst)" 'P1, P1'
Check 'E14' 'J' "P$($net['J'].Pos), $(Pr $net['J'].Best $net['J'].Worst)" "P2, P2$($ND)P3"
Check 'E14' 'H' "P$($net['H'].Pos), $(Pr $net['H'].Best $net['H'].Worst)" "P3, P2$($ND)P3"
Check 'E14' 'mixed F' "P$($mixed['F'].Pos)" 'P2'

# E15: unknown strategy of one and of several rivals does not improve their position (case 7)
$Lrem = 40; $classStints = @(26, 27, 28)     # full stints of the same car model in the class (car W)
function N3($stints, $a) { $lo = ($stints | Measure-Object -Minimum).Minimum; $hi = ($stints | Measure-Object -Maximum).Maximum; @((N-Stops $Lrem $hi $a), (N-Stops $Lrem (Med $stints) $a), (N-Stops $Lrem $lo $a)) }
$nK = N3 $classStints 20; $nU1 = N3 $classStints 14; $nU2 = N3 $classStints 3
"E15 n: W $($nK -join '/')  U1 $($nU1 -join '/')  U2 $($nU2 -join '/')  (lo/mid/hi)"
$cls = @(
  @{ Name = 'W'; Act = 1; G = 0.0; N = $nK; L = $Lst; Rho = @(0, 0, 0) },
  @{ Name = 'O'; Act = 2; G = 45.0; N = @(1, 1, 1); L = $Lst; Rho = @(0, 0, 0) },
  @{ Name = 'U1'; Act = 3; G = 50.0; N = $nU1; L = $Lst; Rho = @(0, 0, 0) },
  @{ Name = 'U2'; Act = 4; G = 95.0; N = $nU2; L = $Lst; Rho = @(0, 0, 0) })
$naive = @($cls | ForEach-Object { $h = $_.Clone(); if ($h.Name -like 'U*') { $h.N = @(0, 0, 0) }; $h })
$net = Get-Net $cls; $nv = Get-Net $naive
foreach ($k in $net.Keys) { $v = $net[$k]; "E15 $k NT $(Fx $v.Mid 0) [$(Fx $v.Lo 0)..$(Fx $v.Hi 0)] net P$($v.Pos) range $(Pr $v.Best $v.Worst)" }
"E15 naive 0 stops: " + (($nv.Keys | ForEach-Object { "$_ P$($nv[$_].Pos) $(Pr $nv[$_].Best $nv[$_].Worst)" }) -join ', ')
Check 'E15' 'n W' "$($nK[1]) ($($nK[0])$ND$($nK[2]))" "2 (2$($ND)2)"
Check 'E15' 'n U1' "$($nU1[1]) ($($nU1[0])$ND$($nU1[2]))" "1 (1$($ND)2)"
Check 'E15' 'n U2' "$($nU2[1]) ($($nU2[0])$ND$($nU2[2]))" "1 (1$($ND)1)"
foreach ($p in @(@('O', "P1, P1$($ND)P2"), @('U1', "P2, P1$($ND)P4"), @('W', "P3, P2$($ND)P3"), @('U2', "P4, P3$($ND)P4"))) {
  $v = $net[$p[0]]; Check 'E15' $p[0] "P$($v.Pos), $(Pr $v.Best $v.Worst)" $p[1]
}
Check 'E15' 'U1 NT' "$(Fx $net['U1'].Mid 0) [$(Fx $net['U1'].Lo 0)..$(Fx $net['U1'].Hi 0)]" '110 [107..176]'
Check 'E15' 'naive O' "P$($nv['O'].Pos)" 'P3'
Check 'E15' 'naive U1' "P$($nv['U1'].Pos), $(Pr $nv['U1'].Best $nv['U1'].Worst)" 'P1, P1'

# E16: only full stints; short, repair, drive-through and splash do not close a full stint (cases 8, 9, 14)
$Sc = 28.0; $sigC = 1.0; $lapNow = 114; $LremR = 36
$visits = @(@{ Lap = 27; Kind = 'Stop'; S = 28.4 }, @{ Lap = 34; Kind = 'Stop'; S = 27.9 }, @{ Lap = 62; Kind = 'Stop'; S = 27.6 }, @{ Lap = 89; Kind = 'Stop'; S = 28.2 },
            @{ Lap = 105; Kind = 'Stop'; S = 61.0 }, @{ Lap = 108; Kind = 'DriveThrough'; S = 0.0 }, @{ Lap = 111; Kind = 'Stop'; S = 8.0 })
$normalS = @(); $prevLap = 0; $stints = @()
foreach ($v in $visits) {
  $len = $v.Lap - $prevLap; $prevLap = $v.Lap
  $normal = $false
  if ($v.Kind -eq 'Stop') {
    if ($normalS.Count -ge 3) { $m = Med $normalS; $sig = 1.4826 * (Med ($normalS | ForEach-Object { [math]::Abs($_ - $m) })); $thr = [math]::Max(3.0, 3 * $sig) }
    else { $m = $Sc; $thr = [math]::Max(5.0, 3 * $sigC) }
    $normal = [math]::Abs($v.S - $m) -le $thr
    "E16 visit lap $($v.Lap) S $($v.S): median $(Fx $m 2) threshold $(Fx $thr 2) -> $(if ($normal) { 'normal' } else { 'ANOMALY' })"
    if ($normal) { $normalS += $v.S }
  }
  $stints += [pscustomobject]@{ Len = $len; EndsNormal = $normal; Kind = $v.Kind; Lap = $v.Lap }
}
$cand = @($stints | Where-Object { $_.EndsNormal } | ForEach-Object { $_.Len }); $half = 0.5 * (Med $cand)
$full = @($cand | Where-Object { $_ -ge $half })
$Slo = ($full | Measure-Object -Minimum).Minimum; $Smid = Med $full; $Shi = ($full | Measure-Object -Maximum).Maximum
$aLo = $lapNow - (@($visits | Where-Object { $_.Kind -eq 'Stop' })[-1]).Lap
$aHi = $lapNow - (@($stints | Where-Object { $_.EndsNormal })[-1]).Lap
$n16 = @((N-Stops $LremR $Shi $aLo), (N-Stops $LremR $Smid $aHi), (N-Stops $LremR $Slo $aHi))
$win = @(($lapNow + [math]::Max(0, [math]::Max($Slo, $aHi) - $aHi)), ($lapNow + [math]::Max(0, [math]::Max($Shi, $aLo) - $aLo)))
$all = @($stints | ForEach-Object { $_.Len })
$nNaive = @((N-Stops $LremR ($all | Measure-Object -Maximum).Maximum $aLo), (N-Stops $LremR (Med $all) $aLo), (N-Stops $LremR ($all | Measure-Object -Minimum).Minimum $aLo))
$midLo = N-Stops $LremR $Smid $aLo
"E16 stints $($all -join ',') candidates $($cand -join ',') half-median $(Fx $half 1) full $($full -join ',') S lo/mid/hi $Slo/$Smid/$Shi  a $aLo..$aHi  n $($n16[1]) ($($n16[0])-$($n16[2])) window $($win[0])-$($win[1])  | naive n $($nNaive[1]) ($($nNaive[0])-$($nNaive[2])); mid with a_lo $midLo"
Check 'E16' 'full stints' ($full -join ', ') '27, 28, 27'
Check 'E16' 'S lo/mid/hi' "$Slo/$Smid/$Shi" '27/27/28'
Check 'E16' 'age' "$aLo..$aHi" '3..25'
Check 'E16' 'stops' "$($n16[1]) ($($n16[0])$ND$($n16[2]))" "2 (1$($ND)2)"
Check 'E16' 'window' "$($win[0])$ND$($win[1])" "116$($ND)139"
Check 'E16' 'naive stops' "$($nNaive[1]) ($($nNaive[0])$ND$($nNaive[2]))" "2 (1$($ND)12)"

# E17: stint age above the predicted capacity (case 11)
$st = @(26, 27, 30); $a = 28; $lapNow = 120; $L17 = 56
$lo = ($st | Measure-Object -Minimum).Minimum; $mid = Med $st; $hi = ($st | Measure-Object -Maximum).Maximum
$n17 = @((N-Stops $L17 $hi $a), (N-Stops $L17 $mid $a), (N-Stops $L17 $lo $a))
$w17 = @(($lapNow + [math]::Max(0, [math]::Max($lo, $a) - $a)), ($lapNow + [math]::Max(0, [math]::Max($hi, $a) - $a)))
function N-NoGrow($L, $S, $a) { [math]::Max(0, [math]::Ceiling(($L - ($S - $a)) / $S)) }
$n17bad = @((N-NoGrow $L17 $hi $a), (N-NoGrow $L17 $mid $a), (N-NoGrow $L17 $lo $a))
"E17 n $($n17[1]) ($($n17[0])-$($n17[2])) window $($w17[0])-$($w17[1]) | without growth n $($n17bad[1]) ($($n17bad[0])-$($n17bad[2])), window without clamp $($lapNow + $lo - $a)-$($lapNow + $hi - $a)"
Check 'E17' 'stops' "$($n17[1]) ($($n17[0])$ND$($n17[2]))" "2 (2$($ND)2)"
Check 'E17' 'window' "$($w17[0])$ND$($w17[1])" "120$($ND)122"
Check 'E17' 'without growth' "$($n17bad[1]) ($($n17bad[0])$ND$($n17bad[2]))" "3 (2$($ND)3)"
Check 'E17' 'window without clamp' "$($lapNow + $lo - $a)$ND$($lapNow + $hi - $a)" "118$($ND)122"

# E18: partial last lap: the fraction is counted, not rounded (case 13)
$r = Invoke-Finish @(@{ Name = 'A'; P = 62.70; Pace = 100.0; Rho = 0.0; Stops = @{} }) 10000 (10000 + 3680)
$D = $r.K - 62.70; $a18 = 62.70 - 49.95; $S18 = Med @(25, 25)
$n18 = [math]::Ceiling(($D - ($S18 - $a18)) / $S18)
$Dt = 3680 / 100.0
$bad1 = [math]::Ceiling(($Dt - ($S18 - $a18)) / $S18); $bad2 = [math]::Ceiling(([math]::Floor($D) - ($S18 - $a18)) / $S18); $bad3 = [math]::Ceiling(($D - ($S18 - [math]::Floor($a18))) / $S18)
"E18 P(T_exp) $(Fx $r.PT['A'] 2) K $($r.K) finish $(Fin-Of $r 'A') D $(Fx $D 2) a $(Fx $a18 2) X $(Fx ($D - ($S18 - $a18)) 2) n $n18 | wrong: D=time/pace $(Fx $Dt 2) -> $bad1; floor(D) -> $bad2; floor(a) -> $bad3"
Check 'E18' 'finish' (Fin-Of $r 'A') '100@13730.00'
Check 'E18' 'distance' (Fx $D 2) '37.30'
Check 'E18' 'X' (Fx ($D - ($S18 - $a18)) 2) '25.05'
Check 'E18' 'stops' $n18 '2'
Check 'E18' 'wrong time/pace' $bad1 '1'

# E19: own partial refuel -> shorter next stint, by the FuelTracker formulas of 07 section 5.1 (case 10)
$Cuse = 85.0 * 1.0; $b = 3.10; $mrg = 1; $F = 5.0 + 40.0; $L19 = 50
$nOwn = [math]::Max(0, [math]::Ceiling((($L19 + $mrg) * $b - $F) / $Cuse)); $nFull = [math]::Max(0, [math]::Ceiling((($L19 + $mrg) * $b - $Cuse) / $Cuse))
"E19 laps on fuel $(Fx ($F / $b) 2) (full tank $(Fx ($Cuse / $b) 2))  n_own $nOwn (if a full tank were assumed: $nFull)"
Check 'E19' 'laps on fuel' (Fx ($F / $b) 2) '14.52'
Check 'E19' 'stops' $nOwn '2'
Check 'E19' 'stops if full tank assumed' $nFull '1'

if ($script:fails -gt 0) { "E10+ : $($script:fails) MISMATCH(ES)"; exit 1 } else { "E10+ : all checks match 07 section 13" }
