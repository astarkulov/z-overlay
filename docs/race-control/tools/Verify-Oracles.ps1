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
